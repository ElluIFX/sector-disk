#include "ntfs_parser.h"

#include <algorithm>
#include <cstring>
#include <limits>

namespace sector::ntfs {
namespace {

template<class T>
T Read(std::span<const uint8_t> bytes, size_t offset) {
    T value{};
    std::memcpy(&value, bytes.data() + offset, sizeof(T));
    return value;
}

bool Range(size_t offset, size_t length, size_t size) {
    return offset <= size && length <= size - offset;
}

uint64_t Add(uint64_t a, uint64_t b) {
    return b > UINT64_MAX - a ? UINT64_MAX : a + b;
}

bool ReadName(std::span<const uint8_t> bytes, size_t offset, size_t characters, std::wstring& result) {
    if (characters > 255 || !Range(offset, characters * sizeof(wchar_t), bytes.size())) return false;
    result.resize(characters);
    if (characters) std::memcpy(result.data(), bytes.data() + offset, characters * sizeof(wchar_t));
    return result.find(L'\0') == std::wstring::npos;
}

bool BetterName(uint8_t rank, uint64_t parent, const std::wstring& name, const Record& target) {
    if (target.name.empty() || rank > target.nameRank) return true;
    if (rank < target.nameRank) return false;
    if (parent != target.parent) return parent < target.parent;
    return name < target.name;
}

uint64_t StreamKey(const Stream& stream) {
    auto hash = uint64_t(std::hash<std::wstring>{}(stream.name));
    hash ^= stream.lowestVcn + 0x9e3779b97f4a7c15ull + (hash << 6) + (hash >> 2);
    hash ^= stream.type + 0x9e3779b97f4a7c15ull + (hash << 6) + (hash >> 2);
    return hash;
}

bool SameStreamSegment(const Stream& a, const Stream& b) {
    return a.type == b.type && a.name == b.name && a.lowestVcn == b.lowestVcn;
}

size_t StreamMemory(const Stream& stream) {
    return sizeof(stream) + stream.name.size() * sizeof(wchar_t) + stream.runs.size() * sizeof(Run);
}

}

bool ApplyFixup(std::span<uint8_t> record) {
    if (record.size() < 512 || record.size() > 65536 || std::memcmp(record.data(), "FILE", 4)) return false;
    const auto bytes = std::span<const uint8_t>(record);
    const auto offset = Read<uint16_t>(bytes, 4);
    const auto count = Read<uint16_t>(bytes, 6);
    if (count < 2 || (offset & 1) || offset < 42 || !Range(offset, size_t(count) * 2, record.size())) return false;
    if (record.size() % (count - 1)) return false;
    const auto stride = record.size() / (count - 1);
    if (stride < 512 || stride > 4096 || (stride & (stride - 1)) || offset + count * 2 > stride - 2) return false;
    const auto sequence = Read<uint16_t>(bytes, offset);
    for (size_t i = 1; i < count; ++i) {
        if (Read<uint16_t>(bytes, i * stride - 2) != sequence) return false;
    }
    for (size_t i = 1; i < count; ++i) {
        std::memcpy(record.data() + i * stride - 2, record.data() + offset + i * 2, 2);
    }
    return true;
}

bool ValidateFixedRecord(std::span<const uint8_t> record) {
    if (record.size() < 512 || record.size() > 65536 || std::memcmp(record.data(), "FILE", 4)) return false;
    const auto offset = Read<uint16_t>(record, 4);
    const auto count = Read<uint16_t>(record, 6);
    if (count < 2 || (offset & 1) || offset < 42 || !Range(offset, size_t(count) * 2, record.size()) ||
        record.size() % (count - 1)) return false;
    const auto stride = record.size() / (count - 1);
    if (stride < 512 || stride > 4096 || (stride & (stride - 1)) || offset + count * 2 > stride - 2) return false;
    for (size_t i = 1; i < count; ++i) {
        if (Read<uint16_t>(record, i * stride - 2) != Read<uint16_t>(record, offset + i * 2)) return false;
    }
    return true;
}

bool DecodeRuns(std::span<const uint8_t> bytes, uint64_t lowestVcn, uint64_t highestVcn,
                std::vector<Run>* runs, uint64_t* allocatedClusters) {
    if (highestVcn < lowestVcn && highestVcn != UINT64_MAX) return false;
    uint64_t vcn = lowestVcn;
    int64_t lcn = 0;
    uint64_t allocated = 0;
    size_t offset = 0;
    size_t count = 0;
    while (offset < bytes.size()) {
        const auto header = bytes[offset++];
        if (!header) {
            if (highestVcn == UINT64_MAX) {
                if (vcn != lowestVcn) return false;
            } else if (highestVcn == UINT64_MAX - 1 || vcn != highestVcn + 1) {
                return false;
            }
            if (allocatedClusters) *allocatedClusters = allocated;
            return true;
        }
        const auto lengthBytes = header & 15;
        const auto offsetBytes = header >> 4;
        if (!lengthBytes || lengthBytes > 8 || offsetBytes > 8 ||
            !Range(offset, lengthBytes + offsetBytes, bytes.size()) || ++count > 65536) return false;
        uint64_t clusters = 0;
        for (size_t i = 0; i < lengthBytes; ++i) clusters |= uint64_t(bytes[offset++]) << (i * 8);
        if (!clusters || clusters > UINT64_MAX - vcn) return false;
        int64_t runLcn = -1;
        if (offsetBytes) {
            uint64_t raw = 0;
            for (size_t i = 0; i < offsetBytes; ++i) raw |= uint64_t(bytes[offset++]) << (i * 8);
            if (offsetBytes < 8 && (raw & (uint64_t(1) << (offsetBytes * 8 - 1)))) raw |= UINT64_MAX << (offsetBytes * 8);
            const auto delta = static_cast<int64_t>(raw);
            if ((delta > 0 && lcn > INT64_MAX - delta) || (delta < 0 && lcn < INT64_MIN - delta)) return false;
            lcn += delta;
            if (lcn < 0 || clusters > uint64_t(INT64_MAX - lcn)) return false;
            runLcn = lcn;
            if (clusters > UINT64_MAX - allocated) return false;
            allocated += clusters;
        }
        if (runs) runs->push_back(Run{vcn, clusters, runLcn});
        vcn += clusters;
        if (highestVcn != UINT64_MAX && vcn > highestVcn + 1) return false;
    }
    return false;
}

ParseResult ParseRecord(std::span<const uint8_t> bytes, uint64_t index,
                        uint32_t clusterSize, Record& result, bool captureRuns) {
    result = {};
    auto invalid = [&](ParseFailure reason) { result.failure = reason; return ParseResult::Invalid; };
    if (clusterSize < 512 || clusterSize > 2 * 1024 * 1024 || (clusterSize & (clusterSize - 1))) return invalid(ParseFailure::Header);
    if (bytes.size() < 48 || bytes.size() > 65536 || std::memcmp(bytes.data(), "FILE", 4)) return invalid(ParseFailure::Header);
    const auto recordFlags = Read<uint16_t>(bytes, 22);
    if (!(recordFlags & 1)) return ParseResult::Unused;
    const auto sequence = Read<uint16_t>(bytes, 16);
    const auto first = Read<uint16_t>(bytes, 20);
    const auto used = Read<uint32_t>(bytes, 24);
    const auto allocated = Read<uint32_t>(bytes, 28);
    if (!sequence || index > ReferenceMask || first < 48 || (first & 7) || used > bytes.size() ||
        allocated > bytes.size() || used > allocated || first > used || used - first < 4) return invalid(ParseFailure::Header);
    result.id = index | (uint64_t(sequence) << 48);
    result.base = Read<uint64_t>(bytes, 32);
    result.links = Read<uint16_t>(bytes, 18);
    result.flags = (recordFlags & 2) ? Directory : 0;
    if (index < 16 && index != 5) result.flags |= Metadata;
    size_t offset = first;
    size_t count = 0;
    bool terminated = false;
    while (Range(offset, 4, used)) {
        const auto type = Read<uint32_t>(bytes, offset);
        if (type == 0xffffffffu) { terminated = true; break; }
        if (!Range(offset, 16, used) || ++count > 1024) return invalid(ParseFailure::AttributeBounds);
        const auto length = Read<uint32_t>(bytes, offset + 4);
        const auto nonresident = bytes[offset + 8];
        const auto nameLength = bytes[offset + 9];
        const auto nameOffset = Read<uint16_t>(bytes, offset + 10);
        if (!length || (length & 7) || !Range(offset, length, used) || nonresident > 1 ||
            length < (nonresident ? 64u : 24u)) return invalid(ParseFailure::AttributeBounds);
        const auto attribute = bytes.subspan(offset, length);
        if (nameLength && (nameOffset < (nonresident ? 64 : 24) || !Range(nameOffset, size_t(nameLength) * 2, length)))
            return invalid(ParseFailure::AttributeBounds);
        std::wstring attributeName;
        if (nameLength && !ReadName(attribute, nameOffset, nameLength, attributeName)) return invalid(ParseFailure::Name);
        std::span<const uint8_t> value;
        if (!nonresident) {
            const auto valueLength = Read<uint32_t>(attribute, 16);
            const auto valueOffset = Read<uint16_t>(attribute, 20);
            if (valueOffset < 24 || !Range(valueOffset, valueLength, length)) return invalid(ParseFailure::AttributeBounds);
            value = attribute.subspan(valueOffset, valueLength);
        }
        if (type == 0x10 && !nonresident && value.size() >= 36) {
            result.modified = Read<uint64_t>(value, 8);
            result.attributes = Read<uint32_t>(value, 32);
        } else if (type == 0x30 && !nonresident) {
            if (value.size() < 66 || value[65] > 3) return invalid(ParseFailure::Name);
            const auto parent = Read<uint64_t>(value, 0);
            std::wstring name;
            if (!ReadName(value, 66, value[64], name) || name.empty() || name.find_first_of(L"\\/") != std::wstring::npos)
                return invalid(ParseFailure::Name);
            const auto nameSpace = value[65];
            const uint8_t rank = nameSpace == 3 ? 4 : nameSpace == 1 ? 3 : nameSpace == 0 ? 2 : 1;
            if (BetterName(rank, parent, name, result)) {
                result.parent = parent;
                result.name = std::move(name);
                result.nameRank = rank;
                if (!result.modified) result.modified = Read<uint64_t>(value, 16);
            }
        } else if (type == 0x20) {
            result.attributeList = true;
            result.attributeListResident = !nonresident;
            if (!nonresident) {
                size_t cursor = 0;
                while (Range(cursor, 26, value.size())) {
                    const auto listType = Read<uint32_t>(value, cursor);
                    if (listType == 0xffffffffu || !listType) break;
                    const auto listLength = Read<uint16_t>(value, cursor + 4);
                    if (listLength < 26 || !Range(cursor, listLength, value.size())) return invalid(ParseFailure::AttributeBounds);
                    const auto reference = Read<uint64_t>(value, cursor + 16);
                    if (reference && reference != result.id && result.extensionReferences.size() < 4096)
                        result.extensionReferences.push_back(reference);
                    cursor += listLength;
                }
            }
        }
        if (type == 0x80 || (type == 0xa0 && (result.flags & Directory))) {
            if (result.streams.size() >= 128) { result.flags |= Incomplete; offset += length; continue; }
            Stream stream;
            stream.type = type;
            stream.name = std::move(attributeName);
            if (!nonresident) {
                stream.logical = type == 0x80 ? value.size() : 0;
            } else {
                stream.lowestVcn = Read<uint64_t>(attribute, 16);
                const auto highest = Read<uint64_t>(attribute, 24);
                const auto runOffset = Read<uint16_t>(attribute, 32);
                if (runOffset < 64 || runOffset >= length) return invalid(ParseFailure::RunList);
                uint64_t physicalClusters = 0;
                if (!DecodeRuns(attribute.subspan(runOffset), stream.lowestVcn, highest,
                                captureRuns ? &stream.runs : nullptr, &physicalClusters)) return invalid(ParseFailure::RunList);
                if (physicalClusters > UINT64_MAX / clusterSize) return invalid(ParseFailure::StreamSize);
                stream.allocated = physicalClusters * clusterSize;
                if (!stream.lowestVcn) {
                    stream.logical = type == 0x80 ? Read<uint64_t>(attribute, 48) : 0;
                    if (stream.allocated > uint64_t(INT64_MAX) || stream.logical > uint64_t(INT64_MAX)) return invalid(ParseFailure::StreamSize);
                }
            }
            result.streamMemoryBytes += StreamMemory(stream);
            result.streams.push_back(std::move(stream));
        }
        offset += length;
    }
    if (!terminated) return invalid(ParseFailure::AttributeBounds);
    if (result.attributes & 0x400) result.flags |= Reparse;
    if (result.flags & Directory) result.attributes |= 0x10;
    if (result.name.empty() && !result.base && !result.attributeList && index != 0)
        return index < 16 ? ParseResult::Unused : invalid(ParseFailure::MissingName);
    return ParseResult::Valid;
}

void MergeRecord(Record& base, const Record& extra) {
    if (!base.streamMemoryBytes)
        for (const auto& stream : base.streams) base.streamMemoryBytes += StreamMemory(stream);
    base.flags |= extra.flags & (Incomplete | Reparse);
    if (!extra.name.empty() && BetterName(extra.nameRank, extra.parent, extra.name, base)) {
        base.name = extra.name;
        base.nameRank = extra.nameRank;
        base.parent = extra.parent;
    }
    if (!base.modified) base.modified = extra.modified;
    for (const auto& stream : extra.streams) {
        if (base.streams.size() >= 16 && base.streamIndex.empty()) {
            base.streamIndex.reserve(base.streams.size() * 2);
            for (size_t i = 0; i < base.streams.size(); ++i) base.streamIndex.emplace(StreamKey(base.streams[i]), i);
        }
        bool exists = false;
        const auto key = StreamKey(stream);
        if (base.streamIndex.empty()) {
            exists = std::any_of(base.streams.begin(), base.streams.end(), [&](const auto& item) { return SameStreamSegment(item, stream); });
        } else {
            const auto range = base.streamIndex.equal_range(key);
            for (auto cursor = range.first; cursor != range.second; ++cursor) {
                if (SameStreamSegment(base.streams[cursor->second], stream)) { exists = true; break; }
            }
        }
        if (exists) continue;
        if (base.streams.size() >= 262144) { base.flags |= Incomplete; break; }
        base.streamMemoryBytes += StreamMemory(stream);
        base.streams.push_back(stream);
        if (!base.streamIndex.empty()) base.streamIndex.emplace(key, base.streams.size() - 1);
    }
}

void Sizes(const Record& record, uint64_t& logical, uint64_t& allocated) {
    logical = allocated = 0;
    const auto owner = record.base ? record.base : record.id;
    const bool badClusterFile = (owner & ReferenceMask) == 8 && ((record.flags & Metadata) || record.base);
    for (const auto& stream : record.streams) {
        const auto& name = stream.name;
        const bool badClusterMap = badClusterFile && stream.type == 0x80 && name.size() == 4 && name[0] == L'$' &&
            (name[1] == L'B' || name[1] == L'b') && (name[2] == L'A' || name[2] == L'a') && (name[3] == L'D' || name[3] == L'd');
        // The reserved bad-cluster stream maps volume addresses; sparse holes are not file content.
        if (badClusterMap) logical = Add(logical, stream.allocated);
        else if (!stream.lowestVcn) logical = Add(logical, stream.logical);
        allocated = Add(allocated, stream.allocated);
    }
}

}
