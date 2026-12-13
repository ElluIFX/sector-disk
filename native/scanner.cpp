#include "Sector.Native.h"
#include "ntfs_parser.h"

#include <Windows.h>
#include <winioctl.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstring>
#include <deque>
#include <filesystem>
#include <memory>
#include <mutex>
#include <optional>
#include <span>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

namespace {

constexpr DWORD Sharing = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
constexpr size_t ChunkSize = 4 * 1024 * 1024;
constexpr size_t BatchSize = 2048;
constexpr size_t MaxDeferredRecords = 524288;
constexpr size_t MaxDeferredBytes = 192 * 1024 * 1024;
constexpr size_t MaxDirectoryJobs = 16384;
constexpr size_t MaxQueuedPathCharacters = 4 * 1024 * 1024;
constexpr size_t MaxSeenFileIds = 2000000;

class Handle {
public:
    explicit Handle(HANDLE value = INVALID_HANDLE_VALUE) : value_(value) {}
    ~Handle() { if (valid()) CloseHandle(value_); }
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    Handle(Handle&& other) noexcept : value_(other.value_) { other.value_ = INVALID_HANDLE_VALUE; }
    HANDLE get() const { return value_; }
    bool valid() const { return value_ != INVALID_HANDLE_VALUE && value_ != nullptr; }
private:
    HANDLE value_;
};

class AlignedBuffer {
public:
    explicit AlignedBuffer(size_t size) : size_(size) {
        data_ = static_cast<uint8_t*>(VirtualAlloc(nullptr, size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        if (!data_) throw std::bad_alloc();
    }
    ~AlignedBuffer() { if (data_) VirtualFree(data_, 0, MEM_RELEASE); }
    AlignedBuffer(const AlignedBuffer&) = delete;
    AlignedBuffer& operator=(const AlignedBuffer&) = delete;
    std::span<uint8_t> bytes() { return {data_, size_}; }
private:
    uint8_t* data_ = nullptr;
    size_t size_;
};

std::wstring ErrorMessage(const wchar_t* operation, DWORD code) {
    wchar_t* system = nullptr;
    FormatMessageW(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS,
                   nullptr, code, 0, reinterpret_cast<wchar_t*>(&system), 0, nullptr);
    std::wstring result(operation);
    result += L" (" + std::to_wstring(code) + L")";
    if (system) {
        result += L": ";
        result += system;
        LocalFree(system);
        while (!result.empty() && (result.back() == L'\r' || result.back() == L'\n')) result.pop_back();
    }
    return result;
}

struct OwnedEntry {
    uint64_t id = 0, parent = 0, logical = 0, allocated = 0, modified = 0;
    uint32_t attributes = 0, flags = 0, links = 1;
    std::wstring name;
};

struct DeferredRecord {
    sector::ntfs::Record record;
    bool hasBase = false;
    std::vector<uint64_t> seenExtensions;
    size_t accountedBytes = 0;
};

size_t RecordMemory(const sector::ntfs::Record& record) {
    size_t bytes = sizeof(record) + record.name.size() * sizeof(wchar_t) + record.extensionReferences.size() * sizeof(uint64_t);
    bytes += record.streamIndex.size() * 64;
    bytes += record.streamMemoryBytes;
    return bytes;
}

struct Context {
    std::atomic<bool> cancelled{false};
    std::atomic<bool> paused{false};
    std::atomic<bool> running{false};
    std::atomic<bool> started{false};
    std::mutex pauseMutex;
    std::condition_variable pauseChanged;
    std::mutex completionMutex;
    std::condition_variable completed;
    std::mutex dispatchMutex;
    std::wstring error;
    std::wstring diagnostics;
    std::wstring rootName;
    SectorCallback callback = nullptr;
    void* user = nullptr;
    SectorProgress progress{};
    std::atomic<uint64_t> bytesRead{0};
    std::atomic<uint32_t> skipped{0};
    std::unordered_map<uint64_t, DeferredRecord> deferred;
    size_t deferredBytes = 0;
    std::array<std::atomic<uint64_t>, 9> failures{};
    std::array<std::atomic<uint64_t>, 9> failureSamples{};
    uint64_t deferredCompleted = 0;
    uint64_t deferredLimited = 0;
    uint64_t rootId = 0;
    uint32_t sectorSize = 512;
    std::chrono::steady_clock::time_point lastProgress{};

    bool Checkpoint() {
        if (cancelled.load(std::memory_order_relaxed)) return false;
        if (paused.load(std::memory_order_relaxed)) {
            std::unique_lock lock(pauseMutex);
            pauseChanged.wait(lock, [&] { return !paused.load() || cancelled.load(); });
        }
        return !cancelled.load(std::memory_order_relaxed);
    }

    void Cancel() {
        {
            std::lock_guard lock(pauseMutex);
            cancelled = true;
        }
        pauseChanged.notify_all();
    }

    void Account(DeferredRecord& value) {
        const auto bytes = RecordMemory(value.record) + value.seenExtensions.size() * sizeof(uint64_t);
        deferredBytes = deferredBytes - value.accountedBytes + bytes;
        value.accountedBytes = bytes;
    }

    void ReportFailure(uint32_t category, uint64_t index) {
        if (category >= failures.size()) category = 1;
        failures[category].fetch_add(1, std::memory_order_relaxed);
        uint64_t expected = 0;
        failureSamples[category].compare_exchange_strong(expected, index + 1, std::memory_order_relaxed);
    }

    void BuildDiagnostics() {
        static constexpr const wchar_t* labels[] = {L"none", L"header", L"attribute", L"name", L"runs", L"size", L"missingName", L"fixup", L"api"};
        diagnostics = L"transport=" + std::wstring(progress.mode == 1 ? progress.reserved ? L"MFT_API" : L"RAW_MFT" : L"DIRECTORY") +
                      L"; deferredCompleted=" + std::to_wstring(deferredCompleted) + L"; deferredLimited=" + std::to_wstring(deferredLimited);
        for (size_t i = 1; i < failures.size(); ++i) {
            diagnostics += L"; " + std::wstring(labels[i]) + L"=" + std::to_wstring(failures[i].load());
            const auto sample = failureSamples[i].load();
            if (sample) diagnostics += L"@" + std::to_wstring(sample - 1);
        }
    }

    void DispatchLocked(std::vector<OwnedEntry>& entries) {
        if (!callback) return;
        std::vector<SectorEntry> views;
        views.reserve(entries.size());
        for (const auto& entry : entries) {
            views.push_back(SectorEntry{entry.id, entry.parent, entry.logical, entry.allocated, entry.modified,
                                       entry.attributes, entry.flags, entry.name.c_str(),
                                       static_cast<uint32_t>(entry.name.size()), entry.links});
        }
        progress.bytesRead = bytesRead.load(std::memory_order_relaxed);
        progress.skipped = skipped.load(std::memory_order_relaxed);
        callback(views.empty() ? nullptr : views.data(), static_cast<uint32_t>(views.size()), &progress, user);
        entries.clear();
        lastProgress = std::chrono::steady_clock::now();
    }

    void Pulse(uint32_t phase) {
        std::lock_guard lock(dispatchMutex);
        progress.phase = phase;
        std::vector<OwnedEntry> empty;
        DispatchLocked(empty);
    }

    OwnedEntry MakeEntry(const sector::ntfs::Record& record) const {
        OwnedEntry value;
        value.id = record.id;
        value.parent = record.id == rootId ? 0 : record.parent;
        value.name = record.id == rootId ? rootName : record.name;
        value.modified = record.modified;
        value.attributes = record.attributes;
        value.flags = record.flags;
        value.links = record.links;
        sector::ntfs::Sizes(record, value.logical, value.allocated);
        return value;
    }

    bool FinishReady(uint64_t id, std::vector<OwnedEntry>& batch) {
        auto found = deferred.find(id);
        if (found == deferred.end()) return false;
        const auto& value = found->second;
        if (!value.hasBase || !value.record.attributeList || !value.record.attributeListResident || value.record.name.empty()) return false;
        for (auto expected : value.record.extensionReferences) {
            if (std::find(value.seenExtensions.begin(), value.seenExtensions.end(), expected) == value.seenExtensions.end()) return false;
        }
        batch.push_back(MakeEntry(value.record));
        deferredBytes -= value.accountedBytes;
        deferred.erase(found);
        ++deferredCompleted;
        return true;
    }

    void PublishMft(std::vector<sector::ntfs::Record>& records, uint64_t processed) {
        std::lock_guard lock(dispatchMutex);
        progress.phase = 1;
        progress.processed += processed;
        std::vector<OwnedEntry> batch;
        batch.reserve(BatchSize);
        for (auto& record : records) {
            if (record.base) {
                auto found = deferred.find(record.base);
                if (found == deferred.end()) {
                    if (deferred.size() >= MaxDeferredRecords || deferredBytes >= MaxDeferredBytes) { ++skipped; ++deferredLimited; continue; }
                    found = deferred.emplace(record.base, DeferredRecord{}).first;
                }
                auto& deferredRecord = found->second;
                const auto extraBytes = RecordMemory(record);
                if (extraBytes > MaxDeferredBytes - std::min(deferredBytes, MaxDeferredBytes)) {
                    deferredRecord.record.flags |= sector::ntfs::Incomplete;
                    ++skipped;
                    ++deferredLimited;
                    continue;
                }
                sector::ntfs::MergeRecord(deferredRecord.record, record);
                if (deferredRecord.seenExtensions.size() < 4096) {
                    if (std::find(deferredRecord.seenExtensions.begin(), deferredRecord.seenExtensions.end(), record.id) == deferredRecord.seenExtensions.end())
                        deferredRecord.seenExtensions.push_back(record.id);
                }
                else deferredRecord.record.flags |= sector::ntfs::Incomplete;
                Account(deferredRecord);
                FinishReady(record.base, batch);
                if (batch.size() >= BatchSize) DispatchLocked(batch);
                continue;
            }
            if (record.id == rootId) continue;
            auto existing = deferred.find(record.id);
            if (record.attributeList || existing != deferred.end()) {
                if (existing != deferred.end() && RecordMemory(record) > MaxDeferredBytes - std::min(deferredBytes, MaxDeferredBytes)) {
                    deferredBytes -= existing->second.accountedBytes;
                    deferred.erase(existing);
                    existing = deferred.end();
                    record.flags |= sector::ntfs::Incomplete;
                    ++deferredLimited;
                }
                if (existing == deferred.end() && deferred.size() < MaxDeferredRecords &&
                    !(record.flags & sector::ntfs::Incomplete) &&
                    RecordMemory(record) < MaxDeferredBytes - std::min(deferredBytes, MaxDeferredBytes))
                    existing = deferred.emplace(record.id, DeferredRecord{}).first;
                if (existing != deferred.end()) {
                    auto extra = std::move(existing->second.record);
                    existing->second.record = record;
                    existing->second.hasBase = true;
                    sector::ntfs::MergeRecord(existing->second.record, extra);
                    Account(existing->second);
                } else { record.flags |= sector::ntfs::Incomplete; ++deferredLimited; }
            }
            if (record.flags & sector::ntfs::Directory) ++progress.directories;
            else ++progress.files;
            if (!FinishReady(record.id, batch) && !record.name.empty()) batch.push_back(MakeEntry(record));
            if (batch.size() == BatchSize) DispatchLocked(batch);
        }
        if (!batch.empty() || std::chrono::steady_clock::now() - lastProgress > std::chrono::milliseconds(100))
            DispatchLocked(batch);
    }

    void FinishDeferred() {
        std::lock_guard lock(dispatchMutex);
        std::vector<OwnedEntry> batch;
        batch.reserve(BatchSize);
        for (auto& [id, deferredRecord] : deferred) {
            if (cancelled.load()) break;
            if (!deferredRecord.hasBase || deferredRecord.record.name.empty()) {
                ++skipped;
                ReportFailure(6, id & sector::ntfs::ReferenceMask);
                continue;
            }
            for (auto expected : deferredRecord.record.extensionReferences) {
                if (std::find(deferredRecord.seenExtensions.begin(), deferredRecord.seenExtensions.end(), expected) == deferredRecord.seenExtensions.end())
                    deferredRecord.record.flags |= sector::ntfs::Incomplete;
            }
            batch.push_back(MakeEntry(deferredRecord.record));
            if (batch.size() == BatchSize) DispatchLocked(batch);
        }
        if (!batch.empty()) DispatchLocked(batch);
        deferred.clear();
        deferredBytes = 0;
    }
};

bool ReadAt(HANDLE volume, uint64_t offset, std::span<uint8_t> output, Context& context) {
    if (offset > INT64_MAX || output.size() > MAXDWORD) return false;
    const auto sector = context.sectorSize;
    if ((offset % sector) || (output.size() % sector) || (reinterpret_cast<uintptr_t>(output.data()) % sector)) {
        const auto alignedOffset = offset - offset % sector;
        const auto inside = static_cast<size_t>(offset - alignedOffset);
        const auto alignedLength = (inside + output.size() + sector - 1) / sector * sector;
        if (alignedLength > MAXDWORD) return false;
        AlignedBuffer aligned(alignedLength);
        if (!ReadAt(volume, alignedOffset, aligned.bytes(), context)) return false;
        std::memcpy(output.data(), aligned.bytes().data() + inside, output.size());
        return true;
    }
    LARGE_INTEGER position{};
    position.QuadPart = static_cast<int64_t>(offset);
    if (!SetFilePointerEx(volume, position, nullptr, FILE_BEGIN)) {
        context.error = ErrorMessage(L"Seeking the read-only volume", GetLastError());
        return false;
    }
    size_t read = 0;
    while (read < output.size()) {
        if (!context.Checkpoint()) return false;
        DWORD returned = 0;
        if (!ReadFile(volume, output.data() + read, static_cast<DWORD>(output.size() - read), &returned, nullptr) || !returned) {
            const auto error = GetLastError();
            const auto operation = L"Reading raw volume bytes at " + std::to_wstring(offset + read);
            context.error = ErrorMessage(operation.c_str(), error);
            return false;
        }
        read += returned;
        context.bytesRead.fetch_add(returned, std::memory_order_relaxed);
    }
    return true;
}

bool ValidateMap(std::vector<sector::ntfs::Run>& runs, uint64_t length, uint32_t clusterSize, uint64_t totalClusters) {
    std::sort(runs.begin(), runs.end(), [](const auto& a, const auto& b) { return a.vcn < b.vcn; });
    uint64_t next = 0;
    for (const auto& run : runs) {
        if (run.vcn != next || !run.clusters || run.clusters > UINT64_MAX - next || run.lcn < 0 ||
            uint64_t(run.lcn) >= totalClusters || run.clusters > totalClusters - uint64_t(run.lcn)) return false;
        next += run.clusters;
    }
    return next <= UINT64_MAX / clusterSize && next * clusterSize >= length;
}

bool GetRetrievalMap(const std::wstring& root, std::vector<sector::ntfs::Run>& runs) {
    const auto path = root + L"$MFT";
    Handle mft(CreateFileW(path.c_str(), GENERIC_READ, Sharing, nullptr, OPEN_EXISTING,
                           FILE_FLAG_BACKUP_SEMANTICS, nullptr));
    if (!mft.valid()) return false;
    std::vector<uint8_t> output(65536);
    STARTING_VCN_INPUT_BUFFER input{};
    for (size_t page = 0; page < 4096; ++page) {
        DWORD returned = 0;
        const auto ok = DeviceIoControl(mft.get(), FSCTL_GET_RETRIEVAL_POINTERS, &input, sizeof(input),
                                        output.data(), static_cast<DWORD>(output.size()), &returned, nullptr);
        const auto error = ok ? ERROR_SUCCESS : GetLastError();
        if ((!ok && error != ERROR_MORE_DATA) || returned < offsetof(RETRIEVAL_POINTERS_BUFFER, Extents)) return false;
        const auto* data = reinterpret_cast<const RETRIEVAL_POINTERS_BUFFER*>(output.data());
        const auto capacity = (returned - offsetof(RETRIEVAL_POINTERS_BUFFER, Extents)) / sizeof(data->Extents[0]);
        if (!data->ExtentCount || data->ExtentCount > capacity || data->StartingVcn.QuadPart < 0) return false;
        auto vcn = static_cast<uint64_t>(data->StartingVcn.QuadPart);
        for (DWORD i = 0; i < data->ExtentCount; ++i) {
            if (data->Extents[i].NextVcn.QuadPart <= static_cast<int64_t>(vcn) || runs.size() >= 65536) return false;
            const auto end = static_cast<uint64_t>(data->Extents[i].NextVcn.QuadPart);
            runs.push_back({vcn, end - vcn, data->Extents[i].Lcn.QuadPart});
            vcn = end;
        }
        if (ok) return true;
        if (vcn <= static_cast<uint64_t>(input.StartingVcn.QuadPart)) return false;
        input.StartingVcn.QuadPart = static_cast<int64_t>(vcn);
    }
    return false;
}

bool ReadStream(HANDLE volume, uint64_t offset, std::span<uint8_t> output,
                const std::vector<sector::ntfs::Run>& runs, uint32_t clusterSize, Context& context) {
    size_t written = 0;
    auto found = std::upper_bound(runs.begin(), runs.end(), offset / clusterSize,
                                 [](uint64_t vcn, const auto& run) { return vcn < run.vcn; });
    if (found == runs.begin()) return false;
    --found;
    while (written < output.size()) {
        if (found == runs.end() || found->lcn < 0 || found->vcn > UINT64_MAX / clusterSize ||
            found->clusters > UINT64_MAX / clusterSize) return false;
        const auto begin = found->vcn * clusterSize;
        const auto length = found->clusters * clusterSize;
        if (offset < begin || offset - begin >= length) return false;
        const auto inside = offset - begin;
        const auto count = static_cast<size_t>(std::min<uint64_t>(output.size() - written, length - inside));
        const auto physical = uint64_t(found->lcn) * clusterSize;
        if (physical > UINT64_MAX - inside || !ReadAt(volume, physical + inside, output.subspan(written, count), context))
            return false;
        offset += count;
        written += count;
        ++found;
    }
    return true;
}

bool BootstrapMap(HANDLE volume, const NTFS_VOLUME_DATA_BUFFER& info, Context& context,
                  std::vector<sector::ntfs::Run>& runs) {
    AlignedBuffer first(info.BytesPerFileRecordSegment);
    if (info.MftStartLcn.QuadPart < 0 || uint64_t(info.MftStartLcn.QuadPart) > UINT64_MAX / info.BytesPerCluster) {
        context.error = L"The NTFS MFT starting cluster is invalid.";
        return false;
    }
    if (!ReadAt(volume, uint64_t(info.MftStartLcn.QuadPart) * info.BytesPerCluster, first.bytes(), context)) {
        if (context.error.empty()) context.error = ErrorMessage(L"Reading the first raw MFT record", GetLastError());
        return false;
    }
    if (!sector::ntfs::ApplyFixup(first.bytes())) {
        context.error = L"The first raw MFT record failed its update-sequence integrity check.";
        return false;
    }
    sector::ntfs::Record record;
    if (sector::ntfs::ParseRecord(first.bytes(), 0, info.BytesPerCluster, record, true) != sector::ntfs::ParseResult::Valid)
    {
        context.error = L"The first MFT record has invalid attribute boundaries.";
        return false;
    }
    auto append = [&](const sector::ntfs::Record& source) {
        for (const auto& stream : source.streams) {
            if (stream.type == 0x80 && stream.name.empty()) runs.insert(runs.end(), stream.runs.begin(), stream.runs.end());
        }
    };
    append(record);
    std::unordered_set<uint64_t> fetched;
    for (auto reference : record.extensionReferences) {
        if (!context.Checkpoint() || !fetched.insert(reference).second) continue;
        if (fetched.size() > 4096) return false;
        NTFS_FILE_RECORD_INPUT_BUFFER input{};
        input.FileReferenceNumber.QuadPart = static_cast<LONGLONG>(reference & sector::ntfs::ReferenceMask);
        std::vector<uint8_t> bytes(sizeof(NTFS_FILE_RECORD_OUTPUT_BUFFER) + info.BytesPerFileRecordSegment);
        DWORD returned = 0;
        if (!DeviceIoControl(volume, FSCTL_GET_NTFS_FILE_RECORD, &input, sizeof(input), bytes.data(),
                             static_cast<DWORD>(bytes.size()), &returned, nullptr)) return false;
        const auto* output = reinterpret_cast<const NTFS_FILE_RECORD_OUTPUT_BUFFER*>(bytes.data());
        if (returned < offsetof(NTFS_FILE_RECORD_OUTPUT_BUFFER, FileRecordBuffer) ||
            output->FileRecordLength != info.BytesPerFileRecordSegment ||
            (uint64_t(output->FileReferenceNumber.QuadPart) & sector::ntfs::ReferenceMask) != (reference & sector::ntfs::ReferenceMask) ||
            returned - offsetof(NTFS_FILE_RECORD_OUTPUT_BUFFER, FileRecordBuffer) < output->FileRecordLength) return false;
        auto raw = std::span<uint8_t>(const_cast<uint8_t*>(output->FileRecordBuffer), output->FileRecordLength);
        sector::ntfs::Record extra;
        if (sector::ntfs::ParseRecord(raw, reference & sector::ntfs::ReferenceMask, info.BytesPerCluster, extra, true) !=
            sector::ntfs::ParseResult::Valid || extra.base != record.id || extra.id != reference) return false;
        append(extra);
    }
    return !runs.empty();
}

struct MftChunk {
    uint64_t firstRecord;
    uint32_t records;
    std::unique_ptr<AlignedBuffer> data;
};

bool GetMftRecord(HANDLE volume, uint64_t requested, uint32_t recordSize, std::vector<uint8_t>& buffer,
                  uint64_t& actual, std::span<uint8_t>& record, Context& context) {
    NTFS_FILE_RECORD_INPUT_BUFFER input{};
    input.FileReferenceNumber.QuadPart = static_cast<int64_t>(requested);
    DWORD returned = 0;
    if (!DeviceIoControl(volume, FSCTL_GET_NTFS_FILE_RECORD, &input, sizeof(input), buffer.data(),
                         static_cast<DWORD>(buffer.size()), &returned, nullptr)) return false;
    const auto* output = reinterpret_cast<const NTFS_FILE_RECORD_OUTPUT_BUFFER*>(buffer.data());
    constexpr auto header = offsetof(NTFS_FILE_RECORD_OUTPUT_BUFFER, FileRecordBuffer);
    if (returned < header || output->FileRecordLength != recordSize || returned - header < recordSize) {
        SetLastError(ERROR_INVALID_DATA);
        return false;
    }
    actual = uint64_t(output->FileReferenceNumber.QuadPart) & sector::ntfs::ReferenceMask;
    if (actual > requested) { SetLastError(ERROR_INVALID_DATA); return false; }
    record = {const_cast<uint8_t*>(output->FileRecordBuffer), recordSize};
    context.bytesRead.fetch_add(recordSize, std::memory_order_relaxed);
    return true;
}

bool RestoreApiRecord(std::span<uint8_t> bytes) {
    // The file-system image is already fixed up; its USA can predate cached metadata changes.
    return bytes.size() >= 48 && std::memcmp(bytes.data(), "FILE", 4) == 0;
}

int ScanMftApi(Context& context, const std::wstring& device, const std::wstring& root,
               const NTFS_VOLUME_DATA_BUFFER& info, uint32_t threadCount) {
    Handle probe(CreateFileW(device.c_str(), GENERIC_READ, Sharing, nullptr, OPEN_EXISTING, 0, nullptr));
    if (!probe.valid()) return -1;
    std::vector<uint8_t> buffer(sizeof(NTFS_FILE_RECORD_OUTPUT_BUFFER) + info.BytesPerFileRecordSegment);
    uint64_t actual = 0;
    std::span<uint8_t> bytes;
    if (!GetMftRecord(probe.get(), 5, info.BytesPerFileRecordSegment, buffer, actual, bytes, context) || actual != 5 ||
        !RestoreApiRecord(bytes)) {
        context.error = ErrorMessage(L"Reading the NTFS root through the MFT API", GetLastError());
        return -1;
    }
    sector::ntfs::Record rootRecord;
    if (sector::ntfs::ParseRecord(bytes, actual, info.BytesPerCluster, rootRecord) != sector::ntfs::ParseResult::Valid ||
        !(rootRecord.flags & sector::ntfs::Directory)) {
        context.error = L"The NTFS MFT API returned an invalid root record.";
        return -1;
    }
    context.error.clear();
    context.rootName = root;
    context.rootId = rootRecord.id;
    context.progress.mode = 1;
    context.progress.reserved = 1;
    context.progress.total = uint64_t(info.MftValidDataLength.QuadPart) / info.BytesPerFileRecordSegment;
    context.progress.directories = 1;
    context.progress.phase = 1;
    if (rootRecord.attributeList) {
        auto& value = context.deferred[rootRecord.id];
        value.record = rootRecord;
        value.hasBase = true;
        context.Account(value);
    }
    {
        std::lock_guard lock(context.dispatchMutex);
        std::vector<OwnedEntry> initial{context.MakeEntry(rootRecord)};
        context.DispatchLocked(initial);
    }
    const auto total = context.progress.total;
    std::atomic<uint64_t> nextRange{0};
    std::atomic<bool> failed{false};
    constexpr uint64_t rangeSize = 16384;
    auto worker = [&] {
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
        try {
            Handle volume(CreateFileW(device.c_str(), GENERIC_READ, Sharing, nullptr, OPEN_EXISTING, 0, nullptr));
            if (!volume.valid()) { failed = true; context.Cancel(); return; }
            std::vector<uint8_t> output(sizeof(NTFS_FILE_RECORD_OUTPUT_BUFFER) + info.BytesPerFileRecordSegment);
            std::vector<sector::ntfs::Record> records;
            records.reserve(BatchSize);
            uint64_t processed = 0;
            while (context.Checkpoint()) {
                const auto begin = nextRange.fetch_add(rangeSize);
                if (begin >= total) break;
                auto cursor = std::min(total, begin + rangeSize) - 1;
                for (;;) {
                    if (!context.Checkpoint()) break;
                    uint64_t returnedRecord = 0;
                    std::span<uint8_t> recordBytes;
                    if (!GetMftRecord(volume.get(), cursor, info.BytesPerFileRecordSegment, output, returnedRecord, recordBytes, context)) {
                        ++context.skipped;
                        context.ReportFailure(8, cursor);
                        ++processed;
                        if (cursor == begin) break;
                        --cursor;
                    } else {
                        if (returnedRecord < begin) { processed += cursor - begin + 1; break; }
                        processed += cursor - returnedRecord + 1;
                        if (!RestoreApiRecord(recordBytes)) { ++context.skipped; context.ReportFailure(7, returnedRecord); }
                        else {
                            sector::ntfs::Record parsed;
                            const auto state = sector::ntfs::ParseRecord(recordBytes, returnedRecord, info.BytesPerCluster, parsed);
                            if (state == sector::ntfs::ParseResult::Valid) records.push_back(std::move(parsed));
                            else if (state == sector::ntfs::ParseResult::Invalid) {
                                ++context.skipped;
                                context.ReportFailure(static_cast<uint32_t>(parsed.failure), returnedRecord);
                            }
                        }
                        if (returnedRecord == begin) break;
                        cursor = returnedRecord - 1;
                    }
                    if (records.size() >= BatchSize || processed >= BatchSize) {
                        context.PublishMft(records, processed);
                        records.clear();
                        processed = 0;
                    }
                }
            }
            if (processed || !records.empty()) context.PublishMft(records, processed);
        } catch (...) { failed = true; context.Cancel(); }
    };
    std::vector<std::thread> workers;
    try {
        for (uint32_t i = 0; i < std::min(threadCount, 8u); ++i) workers.emplace_back(worker);
    } catch (...) { failed = true; context.Cancel(); }
    for (auto& thread : workers) if (thread.joinable()) thread.join();
    if (failed) { context.error = L"The native MFT API worker could not allocate or process a bounded scan batch."; return -3; }
    if (context.cancelled.load()) return 1;
    context.FinishDeferred();
    return 0;
}

int ScanMft(Context& context, const std::wstring& path, uint32_t threadCount) {
    auto unavailable = [&](const wchar_t* operation, DWORD code) {
        context.error = ErrorMessage(operation, code);
        return -1;
    };
    wchar_t volumeRoot[MAX_PATH]{};
    if (!GetVolumePathNameW(path.c_str(), volumeRoot, MAX_PATH)) return unavailable(L"Resolving the MFT volume", GetLastError());
    auto root = std::wstring(volumeRoot);
    auto supplied = std::filesystem::path(path).lexically_normal().wstring();
    while (supplied.size() > root.size() && (supplied.back() == L'\\' || supplied.back() == L'/')) supplied.pop_back();
    if (_wcsicmp(supplied.c_str(), root.c_str()) != 0 && _wcsicmp((supplied + L"\\").c_str(), root.c_str()) != 0)
        return unavailable(L"Direct MFT scanning requires a volume root", ERROR_NOT_SUPPORTED);
    wchar_t volumeGuid[MAX_PATH]{};
    if (!GetVolumeNameForVolumeMountPointW(root.c_str(), volumeGuid, MAX_PATH)) return unavailable(L"Resolving the volume device", GetLastError());
    auto device = std::wstring(volumeGuid);
    if (!device.empty() && device.back() == L'\\') device.pop_back();
    if (root.size() == 3 && root[1] == L':') device = L"\\\\.\\" + root.substr(0, 2);
    Handle volume(CreateFileW(device.c_str(), GENERIC_READ, Sharing, nullptr, OPEN_EXISTING,
                              FILE_FLAG_NO_BUFFERING, nullptr));
    if (!volume.valid()) return unavailable(L"Opening the NTFS volume for read-only access", GetLastError());
    DWORD allowedBytes = 0;
    DeviceIoControl(volume.get(), FSCTL_ALLOW_EXTENDED_DASD_IO, nullptr, 0, nullptr, 0, &allowedBytes, nullptr);
    NTFS_VOLUME_DATA_BUFFER info{};
    DWORD returned = 0;
    if (!DeviceIoControl(volume.get(), FSCTL_GET_NTFS_VOLUME_DATA, nullptr, 0, &info, sizeof(info), &returned, nullptr) ||
        returned < sizeof(info) || info.BytesPerFileRecordSegment < 512 || info.BytesPerFileRecordSegment > 65536 ||
        (info.BytesPerFileRecordSegment & (info.BytesPerFileRecordSegment - 1)) || info.BytesPerCluster < 512 ||
        info.BytesPerCluster > 2 * 1024 * 1024 || (info.BytesPerCluster & (info.BytesPerCluster - 1)) ||
        info.BytesPerSector < 512 || info.BytesPerSector > 4096 || (info.BytesPerSector & (info.BytesPerSector - 1)) ||
        info.MftValidDataLength.QuadPart <= 0 || info.TotalClusters.QuadPart <= 0)
        return unavailable(L"Querying supported NTFS volume geometry", GetLastError());
    context.sectorSize = info.BytesPerSector;
    std::vector<sector::ntfs::Run> runs;
    const auto mftLength = static_cast<uint64_t>(info.MftValidDataLength.QuadPart);
    if (!GetRetrievalMap(root, runs) || !ValidateMap(runs, mftLength, info.BytesPerCluster, info.TotalClusters.QuadPart)) {
        runs.clear();
        if (!BootstrapMap(volume.get(), info, context, runs) ||
            !ValidateMap(runs, mftLength, info.BytesPerCluster, info.TotalClusters.QuadPart))
        {
            if (context.error.empty()) context.error = ErrorMessage(L"Reading a complete MFT allocation map", GetLastError());
            context.error += L" [sector=" + std::to_wstring(info.BytesPerSector) +
                             L", cluster=" + std::to_wstring(info.BytesPerCluster) +
                             L", record=" + std::to_wstring(info.BytesPerFileRecordSegment) + L"]";
            return ScanMftApi(context, device, root, info, threadCount);
        }
    }
    AlignedBuffer rootBytes(info.BytesPerFileRecordSegment);
    if (!ReadStream(volume.get(), uint64_t(info.BytesPerFileRecordSegment) * 5, rootBytes.bytes(), runs,
                    info.BytesPerCluster, context) || !sector::ntfs::ApplyFixup(rootBytes.bytes()))
        return ScanMftApi(context, device, root, info, threadCount);
    sector::ntfs::Record rootRecord;
    if (sector::ntfs::ParseRecord(rootBytes.bytes(), 5, info.BytesPerCluster, rootRecord) != sector::ntfs::ParseResult::Valid ||
        !(rootRecord.flags & sector::ntfs::Directory)) return unavailable(L"Parsing the NTFS root record", ERROR_INVALID_DATA);
    context.rootName = root;
    context.rootId = rootRecord.id;
    context.progress.mode = 1;
    context.progress.total = mftLength / info.BytesPerFileRecordSegment;
    context.progress.directories = 1;
    context.progress.phase = 1;
    if (rootRecord.attributeList) {
        auto& value = context.deferred[rootRecord.id];
        value.record = rootRecord;
        value.hasBase = true;
        context.Account(value);
    }
    {
        std::lock_guard lock(context.dispatchMutex);
        std::vector<OwnedEntry> initial{context.MakeEntry(rootRecord)};
        context.DispatchLocked(initial);
    }
    std::mutex queueMutex;
    std::condition_variable ready, room;
    std::deque<MftChunk> queue;
    bool done = false;
    std::atomic<bool> workerFailed{false};
    const size_t queueLimit = std::max<size_t>(2, threadCount);
    std::vector<std::thread> workers;
    workers.reserve(threadCount);
    auto worker = [&] {
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
        try {
            for (;;) {
                MftChunk chunk{};
                {
                    std::unique_lock lock(queueMutex);
                    ready.wait(lock, [&] { return done || !queue.empty() || context.cancelled.load(); });
                    if (context.cancelled.load() || (queue.empty() && done)) return;
                    chunk = std::move(queue.front());
                    queue.pop_front();
                    room.notify_one();
                }
                if (!context.Checkpoint()) return;
                std::vector<sector::ntfs::Record> records;
                records.reserve(chunk.records);
                uint64_t processed = 0;
                for (uint32_t i = 0; i < chunk.records; ++i) {
                    if ((i & 255) == 0 && !context.Checkpoint()) break;
                    ++processed;
                    auto bytes = chunk.data->bytes().subspan(size_t(i) * info.BytesPerFileRecordSegment, info.BytesPerFileRecordSegment);
                    if (std::memcmp(bytes.data(), "FILE", 4)) continue;
                    if (!sector::ntfs::ApplyFixup(bytes)) { ++context.skipped; context.ReportFailure(7, chunk.firstRecord + i); continue; }
                    sector::ntfs::Record record;
                    const auto parsed = sector::ntfs::ParseRecord(bytes, chunk.firstRecord + i, info.BytesPerCluster, record);
                    if (parsed == sector::ntfs::ParseResult::Valid) records.push_back(std::move(record));
                    else if (parsed == sector::ntfs::ParseResult::Invalid) {
                        ++context.skipped;
                        context.ReportFailure(static_cast<uint32_t>(record.failure), chunk.firstRecord + i);
                    }
                }
                context.PublishMft(records, processed);
            }
        } catch (...) {
            workerFailed = true;
            context.Cancel();
            ready.notify_all();
            room.notify_all();
        }
    };
    bool readFailed = false;
    DWORD readError = ERROR_SUCCESS;
    try {
        for (uint32_t i = 0; i < threadCount; ++i) workers.emplace_back(worker);
        const auto recordsPerChunk = static_cast<uint32_t>(ChunkSize / info.BytesPerFileRecordSegment);
        for (uint64_t record = 0; record < context.progress.total && context.Checkpoint();) {
            {
                std::unique_lock lock(queueMutex);
                room.wait_for(lock, std::chrono::milliseconds(100), [&] { return queue.size() < queueLimit || context.cancelled.load(); });
                if (context.cancelled.load()) break;
                if (queue.size() >= queueLimit) continue;
            }
            const auto count = static_cast<uint32_t>(std::min<uint64_t>(recordsPerChunk, context.progress.total - record));
            MftChunk chunk{record, count, std::make_unique<AlignedBuffer>(size_t(count) * info.BytesPerFileRecordSegment)};
            if (!ReadStream(volume.get(), record * info.BytesPerFileRecordSegment, chunk.data->bytes(), runs,
                            info.BytesPerCluster, context)) {
                readFailed = !context.cancelled.load();
                readError = GetLastError();
                break;
            }
            {
                std::lock_guard lock(queueMutex);
                queue.push_back(std::move(chunk));
            }
            ready.notify_one();
            record += count;
        }
    } catch (...) {
        workerFailed = true;
        context.Cancel();
    }
    {
        std::lock_guard lock(queueMutex);
        done = true;
    }
    ready.notify_all();
    room.notify_all();
    for (auto& thread : workers) if (thread.joinable()) thread.join();
    if (workerFailed) { context.error = L"The native MFT worker could not allocate or process a bounded scan batch."; return -3; }
    if (context.cancelled.load()) return 1;
    if (readFailed) { context.error = ErrorMessage(L"Reading the MFT", readError); return -4; }
    context.FinishDeferred();
    return 0;
}

struct DirectoryJob { std::wstring path; uint64_t id; uint32_t depth; };

struct DirectoryScanner {
    Context& context;
    std::mutex queueMutex;
    std::condition_variable ready;
    std::deque<DirectoryJob> jobs;
    size_t queuedCharacters = 0;
    size_t active = 0;
    bool finished = false;
    uint64_t nextId = 2;
    uint32_t clusterSize = 4096;
    std::unordered_set<uint64_t> seenIds;
    std::atomic<bool> idLimit{false};
    std::atomic<DWORD> rootError{ERROR_SUCCESS};

    explicit DirectoryScanner(Context& value) : context(value) {}

    bool Queue(DirectoryJob& job) {
        std::lock_guard lock(queueMutex);
        if (jobs.size() >= MaxDirectoryJobs || job.path.size() > MaxQueuedPathCharacters - queuedCharacters) return false;
        queuedCharacters += job.path.size();
        jobs.push_back(std::move(job));
        ready.notify_one();
        return true;
    }

    uint64_t AllocateId(uint64_t fileId, bool& duplicate) {
        std::lock_guard lock(context.dispatchMutex);
        duplicate = false;
        if (fileId && !idLimit.load()) {
            if (seenIds.size() >= MaxSeenFileIds) idLimit = true;
            else if (!seenIds.insert(fileId).second) { duplicate = true; return 0; }
        }
        return nextId++;
    }

    void Publish(std::vector<OwnedEntry>& batch, uint64_t discovered) {
        std::lock_guard lock(context.dispatchMutex);
        context.progress.phase = 1;
        context.progress.processed += discovered;
        context.progress.total = 0;
        for (const auto& entry : batch) {
            if (entry.flags & sector::ntfs::Directory) ++context.progress.directories;
            else ++context.progress.files;
        }
        if (!batch.empty() || std::chrono::steady_clock::now() - context.lastProgress > std::chrono::milliseconds(100))
            context.DispatchLocked(batch);
    }

    void Child(DirectoryJob& parent, std::wstring name, uint64_t logical, uint64_t allocated,
               uint64_t modified, uint32_t attributes, uint64_t fileId, std::vector<OwnedEntry>& batch,
               std::vector<DirectoryJob>& immediate) {
        if (name == L"." || name == L"..") return;
        bool duplicate = false;
        const auto id = AllocateId(fileId, duplicate);
        if (duplicate) return;
        const bool directory = (attributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
        const bool reparse = (attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        OwnedEntry entry{id, parent.id, directory ? 0 : logical, allocated, modified, attributes,
                         (directory ? sector::ntfs::Directory : 0) | (reparse ? sector::ntfs::Reparse : 0), 1, std::move(name)};
        if (idLimit.load()) entry.flags |= sector::ntfs::Incomplete;
        if (directory && !reparse) {
            auto path = parent.path;
            if (path.back() != L'\\') path += L'\\';
            path += entry.name;
            if (path.size() >= 32760 || parent.depth >= 512) ++context.skipped;
            else {
                DirectoryJob child{std::move(path), id, parent.depth + 1};
                if (!Queue(child)) immediate.push_back(std::move(child));
            }
        }
        batch.push_back(std::move(entry));
    }

    bool EnumerateFast(DirectoryJob& job, std::vector<OwnedEntry>& batch, std::vector<DirectoryJob>& immediate) {
        Handle directory(CreateFileW(job.path.c_str(), FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES, Sharing, nullptr,
                                     OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
        if (!directory.valid()) return false;
        AlignedBuffer buffer(64 * 1024);
        bool restart = true;
        bool emitted = false;
        auto failure = [&] {
            if (emitted) ++context.skipped;
            return emitted;
        };
        while (context.Checkpoint()) {
            const auto kind = restart ? FileIdBothDirectoryRestartInfo : FileIdBothDirectoryInfo;
            if (!GetFileInformationByHandleEx(directory.get(), kind, buffer.bytes().data(),
                                              static_cast<DWORD>(buffer.bytes().size()))) {
                if (GetLastError() == ERROR_NO_MORE_FILES) return true;
                return failure();
            }
            restart = false;
            size_t offset = 0;
            uint64_t discovered = 0;
            for (;;) {
                constexpr size_t header = offsetof(FILE_ID_BOTH_DIR_INFO, FileName);
                if (offset > buffer.bytes().size() || header > buffer.bytes().size() - offset) return failure();
                const auto* data = reinterpret_cast<const FILE_ID_BOTH_DIR_INFO*>(buffer.bytes().data() + offset);
                if ((data->FileNameLength & 1) || data->FileNameLength > buffer.bytes().size() - offset - header ||
                    data->FileNameLength / 2 > 255 || data->EndOfFile.QuadPart < 0 || data->AllocationSize.QuadPart < 0) return failure();
                std::wstring name(data->FileName, data->FileNameLength / 2);
                Child(job, std::move(name), uint64_t(data->EndOfFile.QuadPart), uint64_t(data->AllocationSize.QuadPart),
                      uint64_t(data->LastWriteTime.QuadPart), data->FileAttributes, uint64_t(data->FileId.QuadPart), batch, immediate);
                emitted = true;
                ++discovered;
                if (batch.size() >= BatchSize) Publish(batch, std::exchange(discovered, 0));
                if (!data->NextEntryOffset) break;
                if (data->NextEntryOffset < header || data->NextEntryOffset > buffer.bytes().size() - offset) return failure();
                offset += data->NextEntryOffset;
            }
            Publish(batch, discovered);
            DrainImmediate(immediate);
        }
        return true;
    }

    void EnumerateFind(DirectoryJob& job, std::vector<OwnedEntry>& batch, std::vector<DirectoryJob>& immediate) {
        auto pattern = job.path;
        if (pattern.back() != L'\\') pattern += L'\\';
        pattern += L'*';
        WIN32_FIND_DATAW data{};
        HANDLE search = FindFirstFileExW(pattern.c_str(), FindExInfoBasic, &data, FindExSearchNameMatch, nullptr, FIND_FIRST_EX_LARGE_FETCH);
        if (search == INVALID_HANDLE_VALUE && GetLastError() == ERROR_INVALID_PARAMETER)
            search = FindFirstFileExW(pattern.c_str(), FindExInfoBasic, &data, FindExSearchNameMatch, nullptr, 0);
        if (search == INVALID_HANDLE_VALUE) {
            const auto error = GetLastError();
            if (error == ERROR_FILE_NOT_FOUND && GetFileAttributesW(job.path.c_str()) != INVALID_FILE_ATTRIBUTES) return;
            ++context.skipped;
            if (job.id == context.rootId) rootError = error;
            return;
        }
        uint64_t discovered = 0;
        do {
            if (!context.Checkpoint()) break;
            const auto logical = (uint64_t(data.nFileSizeHigh) << 32) | data.nFileSizeLow;
            auto allocated = logical > UINT64_MAX - clusterSize + 1 ? logical : ((logical + clusterSize - 1) / clusterSize) * clusterSize;
            if (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) allocated = 0;
            else if (data.dwFileAttributes & (FILE_ATTRIBUTE_COMPRESSED | FILE_ATTRIBUTE_SPARSE_FILE)) {
                auto child = job.path + L"\\" + data.cFileName;
                DWORD high = 0;
                SetLastError(ERROR_SUCCESS);
                const auto low = GetCompressedFileSizeW(child.c_str(), &high);
                if (low != INVALID_FILE_SIZE || GetLastError() == ERROR_SUCCESS) allocated = (uint64_t(high) << 32) | low;
            }
            const auto modified = (uint64_t(data.ftLastWriteTime.dwHighDateTime) << 32) | data.ftLastWriteTime.dwLowDateTime;
            Child(job, data.cFileName, logical, allocated, modified, data.dwFileAttributes, 0, batch, immediate);
            if (!batch.empty()) batch.back().flags |= sector::ntfs::Incomplete;
            ++discovered;
            if (batch.size() >= BatchSize) { Publish(batch, std::exchange(discovered, 0)); DrainImmediate(immediate); }
        } while (FindNextFileW(search, &data));
        const auto error = GetLastError();
        FindClose(search);
        if (error != ERROR_NO_MORE_FILES && !context.cancelled.load()) ++context.skipped;
        Publish(batch, discovered);
        DrainImmediate(immediate);
    }

    void DrainImmediate(std::vector<DirectoryJob>& immediate) {
        while (!immediate.empty() && context.Checkpoint()) {
            auto child = std::move(immediate.back());
            immediate.pop_back();
            Enumerate(child);
        }
    }

    void Enumerate(DirectoryJob& job) {
        if (!context.Checkpoint()) return;
        std::vector<OwnedEntry> batch;
        std::vector<DirectoryJob> immediate;
        batch.reserve(BatchSize);
        immediate.reserve(64);
        if (!EnumerateFast(job, batch, immediate)) EnumerateFind(job, batch, immediate);
    }

    int Run(const std::wstring& path, uint32_t threads) {
        const auto attributes = GetFileAttributesW(path.c_str());
        if (attributes == INVALID_FILE_ATTRIBUTES || !(attributes & FILE_ATTRIBUTE_DIRECTORY)) {
            context.error = ErrorMessage(L"Opening the scan folder", attributes == INVALID_FILE_ATTRIBUTES ? GetLastError() : ERROR_DIRECTORY);
            return -5;
        }
        if (attributes & FILE_ATTRIBUTE_REPARSE_POINT) {
            context.error = L"Choose the target folder directly; directory reparse points are not followed.";
            return -5;
        }
        DWORD sectors = 0, bytes = 0, free = 0, total = 0;
        wchar_t root[MAX_PATH]{};
        if (GetVolumePathNameW(path.c_str(), root, MAX_PATH) && GetDiskFreeSpaceW(root, &sectors, &bytes, &free, &total) &&
            sectors && bytes && uint64_t(sectors) * bytes <= UINT32_MAX) clusterSize = sectors * bytes;
        context.progress.mode = 2;
        context.progress.directories = 1;
        context.progress.phase = 1;
        context.rootId = 1;
        {
            std::lock_guard lock(context.dispatchMutex);
            std::vector<OwnedEntry> initial{OwnedEntry{1, 0, 0, 0, 0, attributes, sector::ntfs::Directory, 1, path}};
            context.DispatchLocked(initial);
        }
        jobs.push_back({path, 1, 0});
        queuedCharacters = path.size();
        std::atomic<bool> failed{false};
        auto worker = [&] {
            SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
            try {
                for (;;) {
                    DirectoryJob job{};
                    {
                        std::unique_lock lock(queueMutex);
                        ready.wait_for(lock, std::chrono::milliseconds(100), [&] {
                            return finished || !jobs.empty() || context.cancelled.load();
                        });
                        if (finished || context.cancelled.load()) return;
                        if (jobs.empty()) continue;
                        job = std::move(jobs.front());
                        jobs.pop_front();
                        queuedCharacters -= job.path.size();
                        ++active;
                    }
                    Enumerate(job);
                    {
                        std::lock_guard lock(queueMutex);
                        --active;
                        if (!active && jobs.empty()) finished = true;
                    }
                    ready.notify_all();
                }
            } catch (...) {
                failed = true;
                context.Cancel();
                ready.notify_all();
            }
        };
        std::vector<std::thread> workers;
        try {
            for (uint32_t i = 0; i < threads; ++i) workers.emplace_back(worker);
        } catch (...) {
            failed = true;
            context.Cancel();
            ready.notify_all();
        }
        for (auto& thread : workers) if (thread.joinable()) thread.join();
        if (failed) { context.error = L"The native directory worker could not allocate or process a bounded scan batch."; return -3; }
        if (rootError != ERROR_SUCCESS) {
            context.error = ErrorMessage(L"Reading the scan folder", rootError.load());
            return -5;
        }
        return context.cancelled.load() ? 1 : 0;
    }
};

std::wstring FullPath(const wchar_t* path) {
    auto length = GetFullPathNameW(path, 0, nullptr, nullptr);
    if (!length || length > 32760) return {};
    std::wstring result(length, L'\0');
    const auto written = GetFullPathNameW(path, length, result.data(), nullptr);
    if (!written || written >= length) return {};
    result.resize(written);
    return result;
}

}

void* __cdecl sector_scan_create() {
    try { return new Context(); }
    catch (...) { return nullptr; }
}

int __cdecl sector_scan_run(void* value, const wchar_t* path, int preferMft, uint32_t threads, SectorCallback callback, void* user) {
    auto* context = static_cast<Context*>(value);
    if (!context || !path || !*path || !callback) return -2;
    if (context->started.exchange(true)) { context->error = L"A scan context can only be run once."; return -2; }
    context->running = true;
    context->callback = callback;
    context->user = user;
    int result = -2;
    try {
        auto normalized = FullPath(path);
        if (normalized.empty()) context->error = ErrorMessage(L"Resolving the scan path", GetLastError());
        else {
            const auto available = std::max(1u, std::thread::hardware_concurrency());
            const auto automaticThreads = threads == 0;
            const auto defaultThreads = std::min(available > 2 ? available - 1 : 1, 12u);
            threads = std::clamp(automaticThreads ? defaultThreads : threads, 1u, 16u);
            context->Pulse(0);
            result = context->cancelled.load() ? 1 : preferMft ? ScanMft(*context, normalized, threads) : -1;
            if (result == -1 && !context->cancelled.load()) {
                context->progress = {};
                DirectoryScanner scanner(*context);
                result = scanner.Run(normalized, automaticThreads ? std::min(threads, 8u) : threads);
                if (result == 0) context->error.clear();
            }
            if (context->cancelled.load() && result >= 0) result = 1;
            if (result >= 0) context->Pulse(result == 1 ? 3u : 2u);
        }
    } catch (const std::bad_alloc&) { context->error = L"Not enough memory for a bounded scan batch."; result = -3; }
    catch (...) { context->error = L"The native scanner could not complete the read-only scan."; result = -3; }
    context->deferred.clear();
    context->BuildDiagnostics();
    {
        std::lock_guard lock(context->completionMutex);
        context->running = false;
    }
    context->completed.notify_all();
    return result;
}

void __cdecl sector_scan_cancel(void* value) {
    auto* context = static_cast<Context*>(value);
    if (!context) return;
    context->Cancel();
}

void __cdecl sector_scan_pause(void* value, int paused) {
    auto* context = static_cast<Context*>(value);
    if (!context) return;
    {
        std::lock_guard lock(context->pauseMutex);
        context->paused = paused != 0;
    }
    context->pauseChanged.notify_all();
}

void __cdecl sector_scan_destroy(void* value) {
    auto* context = static_cast<Context*>(value);
    if (!context) return;
    sector_scan_cancel(value);
    if (context->running.load()) {
        std::unique_lock lock(context->completionMutex);
        context->completed.wait(lock, [&] { return !context->running.load(); });
    }
    delete context;
}

const wchar_t* __cdecl sector_scan_error(void* value) {
    auto* context = static_cast<Context*>(value);
    return context ? context->error.c_str() : L"Invalid scan context.";
}

const wchar_t* __cdecl sector_scan_diagnostics(void* value) {
    const auto* context = static_cast<Context*>(value);
    return context ? context->diagnostics.c_str() : L"Invalid scan context.";
}
