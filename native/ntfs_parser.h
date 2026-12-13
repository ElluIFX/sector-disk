#pragma once

#include <cstdint>
#include <span>
#include <string>
#include <unordered_map>
#include <vector>

namespace sector::ntfs {

constexpr uint64_t ReferenceMask = 0x0000ffffffffffffull;
constexpr uint32_t Directory = 1;
constexpr uint32_t Reparse = 2;
constexpr uint32_t Metadata = 4;
constexpr uint32_t Incomplete = 16;

enum class ParseFailure : uint32_t { None, Header, AttributeBounds, Name, RunList, StreamSize, MissingName, Count };

struct Run {
    uint64_t vcn;
    uint64_t clusters;
    int64_t lcn;
};

struct Stream {
    uint32_t type = 0x80;
    std::wstring name;
    uint64_t lowestVcn = 0;
    uint64_t logical = 0;
    uint64_t allocated = 0;
    std::vector<Run> runs;
};

struct Record {
    uint64_t id = 0;
    uint64_t base = 0;
    uint64_t parent = 0;
    uint64_t modified = 0;
    uint32_t attributes = 0;
    uint32_t flags = 0;
    uint32_t links = 0;
    uint8_t nameRank = 0;
    bool attributeList = false;
    bool attributeListResident = false;
    ParseFailure failure = ParseFailure::None;
    std::wstring name;
    std::vector<Stream> streams;
    size_t streamMemoryBytes = 0;
    std::unordered_multimap<uint64_t, size_t> streamIndex;
    std::vector<uint64_t> extensionReferences;
};

enum class ParseResult { Valid, Unused, Invalid };

bool ApplyFixup(std::span<uint8_t> record);
bool ValidateFixedRecord(std::span<const uint8_t> record);
bool DecodeRuns(std::span<const uint8_t> bytes, uint64_t lowestVcn, uint64_t highestVcn,
                std::vector<Run>* runs, uint64_t* allocatedClusters = nullptr);
ParseResult ParseRecord(std::span<const uint8_t> bytes, uint64_t index,
                        uint32_t clusterSize, Record& result, bool captureRuns = false);
void MergeRecord(Record& base, const Record& extra);
void Sizes(const Record& record, uint64_t& logical, uint64_t& allocated);

}
