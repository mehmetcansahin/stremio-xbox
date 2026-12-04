#pragma once
#include <algorithm>
#include <array>
#include <cstdint>

namespace nt
{
// Two recent successful read regions can describe an interleaved demux scan.
// Eviction can use either region immediately. Speculative scheduling requires
// forward revisits of BOTH regions, and expires by byte progress, not time.
// Synchronization and logical-read invalidation belong to ReadWaitTracker.
class ReadRegionTracker
{
  public:
    void clear(int file = -1)
    {
        if (file < 0 || file == file_)
        {
            file_ = -1; regions_ = {}; active_ = 0; ++epoch_; ++revision_;
        }
    }
    void completed(int file, std::int64_t start, std::int64_t end, int piece_length)
    {
        if (file_ != file) { clear(); file_ = file; }
        int const first = static_cast<int>(start / piece_length);
        int const last = static_cast<int>((end - 1) / piece_length);
        int const next = static_cast<int>(end / piece_length);
        Region* match = nullptr;
        for (auto& region : regions_)
            if (region.used && first <= std::int64_t(region.last) + 1 &&
                std::int64_t(last) + 1 >= region.first && (!match || region.used > match->used))
                match = &region;
        bool const created = !match;
        if (created)
        {
            match = &*std::min_element(regions_.begin(), regions_.end(),
                [](auto const& a, auto const& b) { return a.used < b.used; });
            *match = {};
            match->id = ++next_id_;
        }
        auto const old_frontier_piece = match->high_water / piece_length;
        auto const old_other_progress = match->other_progress;
        bool const was_confirmed = match->confirmed;
        if (!created && active_ != match->id) match->revisit_pending = true;
        if (end > match->high_water)
        {
            // Re-reading/backtracking alone neither confirms interleaving nor
            // refreshes the speculative window's progress-based lifetime.
            if (match->revisit_pending) { match->confirmed = true; match->revisit_pending = false; }
            match->high_water = end;
            for (auto const& other : regions_)
                if (&other != match && other.used) match->other_progress = other.high_water;
        }
        // Retain the latest chunk only: a cumulative swept range would merge
        // independent near/far scans once their historical ranges overlap.
        match->first = first; match->last = last; match->next = next; match->used = ++clock_;
        active_ = match->id;
        // Wake the background scheduler on a new piece/confidence/lifetime,
        // not every small decoder chunk within the same piece. Snapshots still
        // carry the exact byte frontier for file offsets and EOF clipping.
        if (created || was_confirmed != match->confirmed || old_other_progress != match->other_progress ||
            old_frontier_piece != match->high_water / piece_length)
            ++revision_;
    }
    int floor(int file) const
    {
        if (file != file_) return -1;
        int result = -1;
        for (auto const& region : regions_)
            if (region.used) result = result < 0 ? region.next : (std::min)(result, region.next);
        return result;
    }
    int count(int file) const
    {
        if (file != file_) return 0;
        return static_cast<int>(std::count_if(regions_.begin(), regions_.end(),
            [](auto const& region) { return region.used != 0; }));
    }
    struct Forecast
    {
        std::uint64_t epoch = 0, revision = 0;
        std::int64_t absolute_start = -1, target = 0;
    };
    Forecast forecast(int file, std::int64_t hint_start, std::int64_t hint_target,
                      std::int64_t maximum_secondary, std::int64_t file_end) const
    {
        Forecast result{epoch_, revision_};
        if (file != file_ || hint_target <= 0 || maximum_secondary <= 0 ||
            !regions_[0].used || !regions_[1].used || !regions_[0].confirmed || !regions_[1].confirmed)
            return result;
        Region const* primary = nullptr;
        for (auto const& region : regions_)
            if (region.high_water >= hint_start && region.high_water - hint_start <= hint_target)
            {
                if (primary) return result; // Ambiguous overlapping regions.
                primary = &region;
            }
        if (!primary) return result; // A new index/seek hint is not a forecast.
        auto const& secondary = &regions_[0] == primary ? regions_[1] : regions_[0];
        if (primary->high_water > secondary.other_progress &&
            primary->high_water - secondary.other_progress > hint_target)
            return result; // One horizon advanced without returning to this region.
        if (secondary.high_water >= file_end) return result;
        result.absolute_start = secondary.high_water;
        result.target = (std::min)({hint_target, maximum_secondary, file_end - secondary.high_water});
        return result;
    }
    std::uint64_t revision() const { return revision_; }
    bool current(Forecast const& snapshot) const { return snapshot.epoch == epoch_ && snapshot.revision == revision_; }
  private:
    struct Region
    {
        int first = 0, last = 0, next = 0;
        std::uint64_t used = 0, id = 0;
        std::int64_t high_water = 0, other_progress = 0;
        bool confirmed = false, revisit_pending = false;
    };
    int file_ = -1;
    std::uint64_t clock_ = 0;
    std::uint64_t next_id_ = 0, active_ = 0, epoch_ = 0, revision_ = 0;
    std::array<Region, 2> regions_{};
};
}
