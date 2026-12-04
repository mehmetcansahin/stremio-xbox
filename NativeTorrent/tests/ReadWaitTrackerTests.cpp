#include "ReadWaitTracker.hpp"
#include <iostream>
#include <stdexcept>

namespace
{
void require(bool value, char const *message) { if (!value) throw std::runtime_error(message); }
void forecast_tests()
{
    constexpr int p = 1024;
    constexpr std::int64_t file_base = 37 * p + 17, file_end = file_base + 1000 * p;
    nt::ReadRegionTracker regions;
    auto read = [&](std::int64_t a, std::int64_t b) { regions.completed(7, file_base + a, file_base + b, p); };
    auto forecast = [&](std::int64_t offset, std::int64_t target = 8192) {
        return regions.forecast(7, file_base + offset, target, 64 * p, file_end);
    };
    read(100 * p, 101 * p);
    read(300 * p, 301 * p);
    read(101 * p, 101 * p + 128);
    require(forecast(301 * p).target == 0, "one revisited scan promoted a single index probe");
    read(301 * p, 301 * p + 128);
    auto both = forecast(301 * p + 128);
    require(both.absolute_start == file_base + 101 * p + 128 && both.target == 8 * p,
            "confirmed scans lost the exact nonzero-file-offset secondary frontier");
    require(forecast(300 * p).absolute_start == both.absolute_start,
            "a delayed primary hint lost its unambiguous advancing region");
    require(forecast(500 * p).target == 0 && forecast(100 * p, 300 * p).target == 0,
            "unknown or ambiguous primary hint guessed a secondary");
    require(forecast(301 * p, 80 * p).target == 64 * p, "secondary exceeded its independent cap");
    auto eof = regions.forecast(7, file_base + 101 * p + 128, 8 * p, 64 * p,
                                file_base + 301 * p + 777);
    require(eof.absolute_start == file_base + 301 * p + 128 && eof.target == 649,
            "secondary forecast ignored exact byte EOF clipping");
    require(regions.forecast(8, file_base, 8 * p, 64 * p, file_end).target == 0,
            "a different file inherited a secondary forecast");
    auto revision = regions.revision();
    read(300 * p, 300 * p + 128); // backwards into the preceding physical piece
    require(regions.revision() == revision, "backtracking alone woke the background scheduler");
    read(301 * p + 128, 302 * p);
    for (int n = 302; n < 311; ++n) read(n * p, (n + 1) * p);
    require(forecast(311 * p).target == 0, "abandoned secondary survived more than one primary horizon");
    revision = regions.revision();
    read(101 * p + 128, 101 * p + 256); // still within the same physical piece
    require(regions.revision() > revision && forecast(311 * p).target == 8 * p,
            "same-piece forward revisit did not renew expired secondary scheduling");
    auto renewed = forecast(311 * p);
    regions.clear(8);
    require(regions.current(renewed), "unrelated file reset invalidated video forecast");
    regions.clear(7);
    require(!regions.current(renewed) && forecast(311 * p).target == 0,
            "seek/zero-hint epoch retained an old forecast");

    // Alternating metadata rereads and backwards-only returns are not evidence
    // of two advancing media regions, even after many region switches.
    for (int n = 0; n < 5; ++n)
    {
        read(100 * p, 100 * p + 512);
        read(300 * p, 300 * p + 512);
    }
    require(forecast(300 * p + 512).target == 0, "repeated fixed probes confirmed interleaving");
    read(100 * p, 100 * p + 128);
    read(300 * p, 300 * p + 128);
    require(forecast(300 * p).target == 0, "backwards-only probes confirmed interleaving");
    read(100 * p + 512, 101 * p);
    read(300 * p + 512, 301 * p);
    require(forecast(301 * p).target == 8 * p, "genuine forward returns failed to confirm scans");
    read(800 * p, 801 * p);
    require(forecast(801 * p).target == 0 && regions.count(7) == 2,
            "third index probe inherited confidence or expanded bounded history");

    // The logical read ID tombstone, not merely clearing the region container,
    // must stop an old completion from restoring forecast confidence.
    nt::ReadWaitTracker waits;
    auto finish = [&](std::uint64_t id, std::int64_t a, std::int64_t b) {
        waits.begin(id, 7, a);
        waits.completed(id, 7, a, b, p);
        waits.end(id);
    };
    finish(1, 100 * p, 101 * p); finish(2, 300 * p, 301 * p);
    finish(3, 101 * p, 102 * p); finish(4, 301 * p, 302 * p);
    auto snapshot = waits.forecast(7, 302 * p, 8 * p, 64 * p, 1000 * p);
    require(snapshot.target > 0, "logical completion fixture never established its secondary");
    waits.begin(5, 7, 102 * p);
    waits.clear_regions(7);
    waits.begin(5, 7, 102 * p); // native polling slice after invalidation
    waits.completed(5, 7, 102 * p, 103 * p, p);
    require(!waits.current(snapshot) && waits.eviction_hint(7).region_count == 0,
            "late native retry completion escaped forecast invalidation");
}
}
int main()
{
    try
    {
        forecast_tests();
        nt::ReadWaitTracker waits;
        auto start = nt::ReadWaitTracker::Clock::time_point{} + std::chrono::seconds(1);
        waits.begin(1, 0, 4096);
        waits.waiting(1, 2, start);
        waits.begin(1, 0, 4096); // the second native polling slice
        waits.waiting(1, 2, start + std::chrono::milliseconds(500));
        require(waits.snapshot(0, 4096, start + std::chrono::milliseconds(749)).milliseconds == 749,
                "retry reset the logical wait");
        require(waits.snapshot(0, 4096, start + std::chrono::milliseconds(750)).milliseconds == 750,
                "the 750ms buffering threshold is not observable");
        require(waits.snapshot(0, 8192, start + std::chrono::seconds(1)).milliseconds == 0,
                "another cursor inherited a wait");
        waits.begin(2, 0, 4096);
        waits.waiting(2, 2, start + std::chrono::milliseconds(700));
        waits.end(1);
        require(waits.snapshot(0, 4096, start + std::chrono::milliseconds(900)).milliseconds == 200,
                "completion erased another logical read");
        waits.invalidate(0);
        waits.begin(2, 0, 4096);
        waits.waiting(2, 2, start + std::chrono::seconds(1));
        require(waits.snapshot().piece == -1, "old retry escaped the seek fence");
        waits.begin(3, 0, 8192);
        waits.waiting(3, 4, start + std::chrono::seconds(2));
        waits.end(2);
        require(waits.snapshot().piece == 4, "old cancellation cleared the new seek read");
        waits.begin(4, 1, 0);
        waits.waiting(4, 5, start);
        waits.invalidate(0);
        require(waits.snapshot(1).piece == 5, "selected-file seek erased subtitle wait");
        waits.invalidate();
        waits.waiting(4, 5);
        require(waits.snapshot().piece == -1, "canceled read recreated wait state");
        waits.end(4);
        waits.begin(0, 0, 0);
        waits.waiting(0, 0, start);
        waits.begin(0, 0, 0);
        require(waits.snapshot(0, 0, start + std::chrono::seconds(1)).milliseconds == 1000,
                "legacy same-offset retry reset the wait");
        waits.begin(0, 0, 65536);
        require(waits.snapshot().piece == -1, "legacy new offset kept the old wait");

        nt::ReadWaitTracker regions;
        constexpr int piece = 2 * 1024 * 1024;
        auto complete = [&](std::uint64_t id, int file, int first, int last) {
            regions.begin(id, file, std::int64_t(first) * piece);
            regions.completed(id, file, std::int64_t(first) * piece, std::int64_t(last) * piece, piece);
            regions.end(id);
        };
        require(regions.eviction_floor(7) == -1, "empty region history created a preference");
        complete(10, 7, 314, 315);
        complete(11, 7, 107, 108);
        complete(12, 7, 315, 316);
        complete(13, 7, 108, 109);
        require(regions.eviction_hint(7).region_count == 2 && regions.eviction_floor(7) == 109,
                "alternating forward regions lost the near frontier");
        require(regions.eviction_floor(8) == -1, "another file inherited video read history");
        regions.begin(14, 7, std::int64_t(316) * piece);
        regions.invalidate(7);
        regions.begin(14, 7, std::int64_t(316) * piece); // old native retry
        regions.completed(14, 7, std::int64_t(316) * piece, std::int64_t(317) * piece, piece);
        require(regions.eviction_floor(7) == -1, "old completion repopulated regions after explicit seek reset");
        complete(15, 7, 2, 3); // new seek generation
        regions.completed(14, 7, std::int64_t(316) * piece, std::int64_t(317) * piece, piece);
        regions.end(14);
        require(regions.eviction_floor(7) == 3, "old completion/cancellation changed new seek history");
        regions.begin(16, 7, std::int64_t(3) * piece);
        regions.waiting(16, 3, start);
        regions.clear_regions(7); // zero hint / EOF / canceled hint
        regions.completed(16, 7, std::int64_t(3) * piece, std::int64_t(4) * piece, piece);
        require(regions.eviction_floor(7) == -1 && regions.snapshot(7).piece == 3,
                "hint clearing restored old history or incorrectly erased the logical wait");
        regions.end(16);
        complete(17, 7, 100, 101);
        complete(18, 7, 310, 311);
        complete(19, 7, 1000, 1001); // third, distant index probe
        require(regions.eviction_hint(7).region_count == 2 && regions.eviction_floor(7) == 311,
                "third region exceeded bounded history or did not replace the oldest region");
        complete(20, 7, 101, 102); // actual near reads restore the near preference
        require(regions.eviction_floor(7) == 102 && regions.eviction_hint(7).region_count == 2,
                "near scan did not recover after a third index probe");
        regions.invalidate(8);
        require(regions.eviction_floor(7) == 102, "subtitle cancellation cleared selected video history");
        regions.invalidate();
        require(regions.eviction_floor(7) == -1, "global cancel did not clear read regions");
        complete(21, 9, 500, 501); // absolute piece offset of a nonzero-offset file
        require(regions.eviction_floor(9) == 501 && regions.eviction_floor(7) == -1,
                "file switch or absolute selected-file offset was not respected");
        std::cout << "ReadWaitTracker tests passed\n";
        return 0;
    }
    catch (std::exception const &error)
    {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
