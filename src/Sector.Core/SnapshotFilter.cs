using System.Globalization;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Text;
using System.Text.RegularExpressions;

namespace Sector.Core;

public sealed class SnapshotFilter
{
    private enum RegexTarget { FileStem, FileName, FullPath }
    private readonly record struct RegexClause(Regex Expression, RegexTarget Target);
    private readonly List<string> _patterns = [];
    private readonly List<RegexClause> _regularExpressions = [];
    private const int MaximumQueryLength = 4096;
    private const int MaximumRegularExpressions = 16;
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(25);
    private readonly TimeSpan _regexTimeBudget;
    public string Query { get; }
    public long MinimumBytes { get; private set; }
    public long MaximumBytes { get; private set; } = long.MaxValue;
    public bool UseAllocatedBytes { get; }
    public bool IsEmpty => _patterns.Count == 0 && _regularExpressions.Count == 0 && MinimumBytes == 0 && MaximumBytes == long.MaxValue;

    public SnapshotFilter(string? query, bool useAllocatedBytes = true, TimeSpan? regexTimeBudget = null)
    {
        Query = query?.Trim() ?? string.Empty;
        if (Query.Length > MaximumQueryLength) throw new FormatException($"The filter exceeds {MaximumQueryLength} characters.");
        _regexTimeBudget = regexTimeBudget ?? TimeSpan.FromSeconds(5);
        if (_regexTimeBudget <= TimeSpan.Zero || _regexTimeBudget > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(regexTimeBudget));
        UseAllocatedBytes = useAllocatedBytes;
        foreach (var token in Tokens(Query))
        {
            if (token.Target is { } target)
            {
                if (_regularExpressions.Count >= MaximumRegularExpressions)
                    throw new FormatException($"A filter supports at most {MaximumRegularExpressions} regular expressions.");
                try { _regularExpressions.Add(new(new Regex(token.Value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, MatchTimeout), target)); }
                catch (ArgumentException error) { throw new FormatException("The regular expression is invalid: " + error.Message, error); }
                continue;
            }
            var value = token.Value;
            if (value.Length > 1 && value[0] is '>' or '<')
            {
                var inclusive = value.Length > 2 && value[1] == '=';
                if (TrySize(value[(inclusive ? 2 : 1)..], out var bytes))
                {
                    if (value[0] == '>') MinimumBytes = Math.Max(MinimumBytes, inclusive || bytes == long.MaxValue ? bytes : bytes + 1);
                    else MaximumBytes = Math.Min(MaximumBytes, inclusive || bytes == 0 ? bytes : bytes - 1);
                    continue;
                }
            }
            _patterns.Add(value);
        }
    }

    public static void Validate(string? query) => _ = new SnapshotFilter(query);

    public bool Matches(ScanSnapshot snapshot, DiskNode node)
        => MatchesCore(snapshot, node, _regularExpressions.Count > 0 ? new RegexEvaluationBudget(_regexTimeBudget, default) : null);

    private bool MatchesCore(ScanSnapshot snapshot, DiskNode node, RegexEvaluationBudget? budget)
    {
        if (node.IsSynthetic) return false;
        var bytes = UseAllocatedBytes ? node.AllocatedBytes : node.LogicalBytes;
        if (!node.IsDirectory && (bytes < MinimumBytes || bytes > MaximumBytes)) return false;
        string? path = null;
        foreach (var pattern in _patterns)
        {
            var value = pattern.Contains('\\') || pattern.Contains('/') ? (path ??= snapshot.BuildPath(node.Id)) : node.Name;
            if (pattern.Contains('*') || pattern.Contains('?'))
            {
                if (!FileSystemName.MatchesSimpleExpression(pattern, value, true)) return false;
            }
            else if (!value.Contains(pattern, StringComparison.OrdinalIgnoreCase)) return false;
        }
        foreach (var clause in _regularExpressions)
        {
            var value = clause.Target switch
            {
                RegexTarget.FileStem => node.Name.AsSpan(0, StemLength(node)),
                RegexTarget.FileName => node.Name.AsSpan(),
                _ => (path ??= snapshot.BuildPath(node.Id)).AsSpan()
            };
            if (!budget!.Match(clause.Expression, value)) return false;
        }
        return _patterns.Count > 0 || _regularExpressions.Count > 0 || !node.IsDirectory;
    }

    private static int StemLength(DiskNode node)
    {
        if (node.IsDirectory) return node.Name.Length;
        var extension = node.Name.LastIndexOf('.');
        return extension > 0 ? extension : node.Name.Length;
    }

    public ScanSnapshot Apply(ScanSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsEmpty) return snapshot;
        var regexBudget = _regularExpressions.Count > 0 ? new RegexEvaluationBudget(_regexTimeBudget, cancellationToken) : null;
        var nodes = snapshot.Nodes;
        var kept = new bool[nodes.Count];
        var order = new int[nodes.Count];
        var inheritedMatch = new bool[nodes.Count];
        var rootIndex = snapshot.ById[snapshot.RootId];
        order[0] = rootIndex;
        var count = 1;
        for (var cursor = 0; cursor < count; cursor++)
        {
            if ((cursor & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var i = order[cursor];
            var node = nodes[i];
            var matches = !inheritedMatch[i] && i != rootIndex && MatchesCore(snapshot, node, regexBudget);
            var bytes = UseAllocatedBytes ? node.AllocatedBytes : node.LogicalBytes;
            var qualifies = node.IsDirectory || bytes >= MinimumBytes && bytes <= MaximumBytes;
            kept[i] = qualifies && (inheritedMatch[i] || matches);
            foreach (var childId in node.Children)
            {
                var child = snapshot.ById[childId];
                order[count++] = child;
                inheritedMatch[child] = inheritedMatch[i] || (node.IsDirectory && matches);
            }
        }
        kept[rootIndex] = true;
        for (var cursor = count - 1; cursor > 0; cursor--)
        {
            if ((cursor & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var i = order[cursor];
            if (kept[i] && !nodes[i].IsSynthetic && snapshot.ById.TryGetValue(nodes[i].ParentId, out var parent)) kept[parent] = true;
        }
        var builder = new SnapshotBuilder(snapshot.RootPath, false);
        for (var i = 0; i < nodes.Count; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var node = nodes[i];
            if (!kept[i] || node.IsSynthetic) continue;
            var own = snapshot.Storage.OwnSize(node);
            var logical = own.Logical;
            var allocated = own.Allocated;
            builder.Add(new(node.Id, node.ParentId, node.Name, logical, allocated, node.IsDirectory,
                node.ModifiedUtc, node.IsReparsePoint, node.IsMetadata, node.IsIncomplete));
        }
        var filtered = builder.Build(snapshot.Stats, cancellationToken);
        return filtered.AsFiltered(snapshot.IsVolumeRoot);
    }

    public static ScanSnapshot Apply(ScanSnapshot snapshot, string? query, bool useAllocatedBytes = true, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new SnapshotFilter(query, useAllocatedBytes).Apply(snapshot, cancellationToken);
    }

    public static bool TrySize(string text, out long bytes)
    {
        bytes = 0;
        var index = 0;
        while (index < text.Length && (char.IsDigit(text[index]) || text[index] == '.')) index++;
        if (index == 0 || !double.TryParse(text[..index], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)) return false;
        var exponent = text[index..].ToUpperInvariant() switch
        {
            "" or "B" => 0, "K" or "KB" or "KIB" => 1, "M" or "MB" or "MIB" => 2,
            "G" or "GB" or "GIB" => 3, "T" or "TB" or "TIB" => 4, _ => -1
        };
        if (exponent < 0 || value < 0) return false;
        var scaled = value * Math.Pow(1024, exponent);
        bytes = scaled >= long.MaxValue ? long.MaxValue : (long)scaled;
        return true;
    }

    private readonly record struct FilterToken(string Value, RegexTarget? Target = null);

    private static IEnumerable<FilterToken> Tokens(string query)
    {
        var position = 0;
        while (position < query.Length)
        {
            while (position < query.Length && char.IsWhiteSpace(query[position])) position++;
            if (position == query.Length) yield break;
            var value = new StringBuilder();
            var quotePosition = position + 1;
            if (query[position] == 'r')
                while (quotePosition < query.Length && query[quotePosition] is >= 'a' and <= 'z') quotePosition++;
            var closingQuote = quotePosition < query.Length ? ClosingQuote(query[quotePosition]) : '\0';
            if (query[position] == 'r' && closingQuote != '\0')
            {
                var prefix = query[position..quotePosition];
                var target = prefix switch
                {
                    "r" => RegexTarget.FileStem,
                    "re" => RegexTarget.FileName,
                    "rp" => RegexTarget.FullPath,
                    _ => throw new FormatException("Unsupported regular-expression prefix: " + prefix)
                };
                position = quotePosition + 1;
                var closed = false;
                while (position < query.Length)
                {
                    var character = query[position++];
                    if (character == '\\' && position < query.Length)
                    {
                        value.Append(character); value.Append(query[position++]);
                    }
                    else if (character == closingQuote) { closed = true; break; }
                    else value.Append(character);
                }
                if (!closed) throw new FormatException("The regular expression is missing its closing quote.");
                if (position < query.Length && !char.IsWhiteSpace(query[position]))
                    throw new FormatException("Separate the regular expression from the next filter with whitespace.");
                yield return new(value.ToString(), target);
            }
            else
            {
                var quoted = false;
                while (position < query.Length)
                {
                    var character = query[position];
                    if (char.IsWhiteSpace(character) && !quoted) break;
                    position++;
                    if (character == '"') quoted = !quoted;
                    else value.Append(character);
                }
                if (value.Length > 0) yield return new(value.ToString());
            }
        }
    }

    private static char ClosingQuote(char opening) => opening switch
    {
        '\'' => '\'', '"' => '"', '\u2018' => '\u2019', '\u201c' => '\u201d', _ => '\0'
    };

    private sealed class RegexEvaluationBudget(TimeSpan budget, CancellationToken cancellationToken)
    {
        private readonly long _limit = Math.Max(1, (long)(budget.TotalSeconds * Stopwatch.Frequency));
        private long _spent;
        public bool Match(Regex expression, ReadOnlySpan<char> value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var started = Stopwatch.GetTimestamp();
            bool matched;
            try { matched = expression.IsMatch(value); }
            catch (RegexMatchTimeoutException error) { throw new TimeoutException("The regular expression exceeded its per-match time limit.", error); }
            finally { _spent += Stopwatch.GetTimestamp() - started; }
            if (_spent > _limit) throw new TimeoutException("The filter exceeded its total regular-expression time budget.");
            return matched;
        }
    }
}
