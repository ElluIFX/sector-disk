#pragma once

#include <cstdint>

#ifdef SECTOR_NATIVE_EXPORTS
#define SECTOR_API extern "C" __declspec(dllexport)
#else
#define SECTOR_API extern "C" __declspec(dllimport)
#endif

struct SectorEntry {
    uint64_t id;
    uint64_t parent;
    uint64_t logical;
    uint64_t allocated;
    uint64_t modified;
    uint32_t attributes;
    uint32_t flags;
    const wchar_t* name;
    uint32_t nameLength;
    uint32_t links;
};

struct SectorProgress {
    uint64_t processed;
    uint64_t total;
    uint64_t files;
    uint64_t directories;
    uint64_t bytesRead;
    uint32_t mode;
    uint32_t phase;
    uint32_t skipped;
    uint32_t reserved;
};

static_assert(sizeof(SectorEntry) == 64);
static_assert(sizeof(SectorProgress) == 56);

using SectorCallback = void(__cdecl*)(const SectorEntry*, uint32_t, const SectorProgress*, void*);

SECTOR_API void* __cdecl sector_scan_create();
SECTOR_API int __cdecl sector_scan_run(void*, const wchar_t*, int, uint32_t, SectorCallback, void*);
SECTOR_API void __cdecl sector_scan_cancel(void*);
SECTOR_API void __cdecl sector_scan_pause(void*, int);
SECTOR_API void __cdecl sector_scan_destroy(void*);
SECTOR_API const wchar_t* __cdecl sector_scan_error(void*);
SECTOR_API const wchar_t* __cdecl sector_scan_diagnostics(void*);
