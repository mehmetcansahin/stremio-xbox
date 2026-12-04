#include "BoundedStore.hpp"
#include "ReadWaitTracker.hpp"
#include <algorithm>
#include <array>
#include <chrono>
#include <fstream>
#include <iostream>
#include <limits>
#include <memory>
#include <stdexcept>
#include <thread>

namespace
{
namespace lt = libtorrent;
constexpr int block = lt::default_block_size;

void require(bool condition, char const* message)
{
    if (!condition) throw std::runtime_error(message);
}

template <class Action> void rejects(Action action, char const* message)
{
    bool rejected = false;
    try { action(); }
    catch (std::exception const&) { rejected = true; }
    require(rejected, message);
}

lt::file_storage single_file(int piece_length, int pieces)
{
    lt::file_storage files;
    files.set_piece_length(piece_length);
    files.add_file("fixture/data.bin", std::int64_t(piece_length) * pieces);
    files.set_num_pieces(pieces);
    return files;
}

std::vector<char> payload(int size, int salt)
{
    std::vector<char> result(size);
    for (int i = 0; i < size; ++i) result[i] = static_cast<char>((i * 37 + i / 17 + salt * 59) & 255);
    return result;
}

// Each case owns exactly one unique directory and one file. Close the Windows
// handle before removing either; never recursively remove a computed path.
struct Fixture
{
    std::filesystem::path directory;
    std::vector<std::pair<std::string, std::string>> events;
    std::unique_ptr<nt::BoundedStore> store;

    Fixture(lt::file_storage const& files, std::int64_t capacity)
    {
        static std::atomic<unsigned> next{0};
        auto const nonce = std::chrono::steady_clock::now().time_since_epoch().count();
        directory = std::filesystem::temp_directory_path() /
            ("stremio-bounded-store-test-" + std::to_string(GetCurrentProcessId()) + "-" +
             std::to_string(nonce) + "-" + std::to_string(next++));
        require(std::filesystem::create_directory(directory), "unique test directory was not created");
        try
        {
            store = std::make_unique<nt::BoundedStore>(directory / "payload.ring", capacity,
                [this](auto const& event, auto const& fields) { events.emplace_back(event, fields); });
            store->configure(files);
        }
        catch (...)
        {
            clean();
            throw;
        }
    }
    ~Fixture() { clean(); }
    void clean() noexcept
    {
        store.reset();
        std::error_code ignored;
        std::filesystem::remove(directory / "payload.ring", ignored);
        std::filesystem::remove(directory, ignored);
    }
};

void write_piece(nt::BoundedStore& store, std::uint64_t epoch, int piece, std::vector<char> const& bytes)
{
    for (int offset = 0; offset < static_cast<int>(bytes.size()); offset += block)
    {
        int count = (std::min)(block, static_cast<int>(bytes.size()) - offset);
        store.write(epoch, piece, offset, bytes.data() + offset, count);
    }
}

void equals_piece(nt::BoundedStore& store, std::uint64_t epoch, int piece,
                  std::vector<char> const& expected, bool verified = true)
{
    std::vector<char> actual(expected.size(), '\x5a');
    store.read(epoch, piece, 0, actual.data(), static_cast<int>(actual.size()), verified, true);
    require(actual == expected, "piece bytes differ from independently generated payload");
}

void capacity_and_transactional_reservation()
{
    Fixture fixture(single_file(block, 4), 2 * block);
    auto& store = *fixture.store;
    auto epoch = store.attach();
    require(store.reserve({0}, {0}), "overlapping pins and demand must consume one slot");
    require(store.stats().allocated == 1 && store.stats().pinned == 1, "pin union slot count is wrong");
    auto bytes = payload(block, 1);
    write_piece(store, epoch, 0, bytes);
    require(store.verify(epoch, 0), "first verification was not recorded");
    auto before = store.stats();
    require(!store.reserve({1, 2}, {}), "insufficient free slots must refuse reservation without eviction");
    rejects([&] { store.reserve({0, 1}, {2}); }, "over-capacity pin union must be rejected");
    rejects([&] { store.reserve({4}, {}); }, "out-of-range piece must be rejected");
    auto after = store.stats();
    require(after.allocated == before.allocated && after.resident == before.resident &&
            after.reserved == before.reserved && after.pinned == before.pinned && after.evicted_pieces == 0,
            "failed reservation changed allocated, verified, or pinned state");
    equals_piece(store, epoch, 0, bytes);
    require(store.verified_bits().count() == 1, "failed reservation changed HAVE state");
    require(std::filesystem::file_size(fixture.directory / "payload.ring") == 2 * block,
            "payload file exceeds the configured hard budget");
    store.detach(epoch);

    Fixture one(single_file(block, 1), block);
    auto one_epoch = one.store->attach();
    require(one.store->reserve({0}, {0}), "one-piece torrent must fit a one-slot pinned cache");
    one.store->detach(one_epoch);
}

void supported_payload_budgets_and_upper_bound()
{
    constexpr std::int64_t mib = 1024 * 1024;
    constexpr std::int64_t two_gib = 2147483648LL;
    static_assert(nt::default_payload_bytes == two_gib && nt::maximum_payload_bytes == two_gib,
                  "native payload default and maximum must both be 2 GiB");
    for (std::int64_t size_mib : {256, 512, 700, 1024})
    {
        Fixture fixture(single_file(2 * int(mib), 1), size_mib * mib);
        require(fixture.store->stats().capacity == size_mib * mib,
                "supported smaller payload budget was changed");
        require(std::filesystem::file_size(fixture.directory / "payload.ring") == size_mib * mib,
                "smaller payload file does not match its configured budget");
    }
    rejects([&] { Fixture fixture(single_file(block, 1), two_gib + 1); },
            "payload above the 2 GiB maximum was accepted");
    rejects([&] { Fixture fixture(single_file(block, 1), (std::numeric_limits<std::int64_t>::max)()); },
            "extreme payload budget bypassed the upper bound");
}

void two_gib_last_slot_boundary_and_eviction_reuse()
{
    constexpr std::int64_t budget = 2147483648LL;
    constexpr int piece_bytes = 2 * 1024 * 1024;
    constexpr int slots = 1024;
    // Reserve every slot, but write only the last one. This reaches the real
    // 2 GiB file boundary without downloading or hashing 2 GiB of test payload.
    Fixture fixture(single_file(piece_bytes, slots + 1), budget);
    auto& store = *fixture.store;
    require(std::filesystem::file_size(fixture.directory / "payload.ring") == budget,
            "2 GiB file allocation was truncated at the signed 32-bit boundary");
    require(store.stats().capacity == budget && store.slot_count() == slots,
            "2 GiB capacity or slot count was truncated");
    std::set<int> demand;
    for (int p = 0; p < slots; ++p) demand.insert(p);
    auto epoch = store.attach();
    require(store.reserve(demand, {}), "2 GiB full slot reservation failed");
    auto original = payload(piece_bytes, 41);
    write_piece(store, epoch, slots - 1, original);
    require(store.hash(epoch, slots - 1, {}, true) ==
                lt::hasher(lt::span<char const>{original.data(), piece_bytes}).final(),
            "high-offset whole-piece hash differs from independent payload");
    require(!store.present(slots - 1), "hash computation prematurely published high-offset bytes");
    store.verify(epoch, slots - 1);
    equals_piece(store, epoch, slots - 1, original);
    std::vector<char> last_block(block + 1);
    store.read(epoch, slots - 1, piece_bytes - block, last_block.data(), block, true, true);
    require(std::equal(original.end() - block, original.end(), last_block.begin()),
            "read ending exactly at 2 GiB returned different bytes");
    rejects([&] { store.read(epoch, slots - 1, piece_bytes - block, last_block.data(), block + 1, true, true); },
            "read crossing the payload end was accepted");
    require(!store.reserve({slots}, {}), "full 2 GiB cache allocated an extra slot");
    auto before = store.stats();
    require(before.allocated == slots && before.resident + before.reserved == budget,
            "full 2 GiB accounting overflowed or exceeded its bound");

    // Keep all other partial reservations wanted, so eviction must release the
    // verified last physical slot and reuse it for a logical piece beyond 2 GiB.
    demand.erase(slots - 1);
    demand.insert(slots);
    store.detach(epoch);
    auto retained = store.retire_and_reserve(demand, {});
    auto next_epoch = store.attach();
    require(!retained.get_bit(lt::piece_index_t(slots - 1)) && !store.present(slots),
            "evicted or newly reserved high slot retained a verified HAVE claim");
    require(store.stats().evicted_pieces == 1 && store.stats().evicted_bytes == piece_bytes,
            "high-slot eviction did not release exactly the intended verified piece");
    rejects([&] { store.read(epoch, slots, 0, last_block.data(), block, false); },
            "old storage epoch accessed the reassigned high slot");
    rejects([&] { store.hash(next_epoch, slots, {}, true); },
            "new reservation treated old high-slot disk bytes as completed blocks");
    rejects([&] { store.write(next_epoch, slots, piece_bytes - block, last_block.data(), block + 1); },
            "write crossing the payload end was accepted");
    auto replacement = payload(piece_bytes, 42);
    write_piece(store, next_epoch, slots, replacement);
    require(store.hash(next_epoch, slots, {}, true) ==
                lt::hasher(lt::span<char const>{replacement.data(), piece_bytes}).final(),
            "reassigned high-slot whole-piece hash differs from new payload");
    rejects([&] { store.read(next_epoch, slots, 0, last_block.data(), block, true, true); },
            "reassigned high-slot media read bypassed hash-pass notification");
    store.verify(next_epoch, slots);
    equals_piece(store, next_epoch, slots, replacement);
    require(store.contiguous(0, budget, piece_bytes) == piece_bytes,
            "logical file offset at 2 GiB was truncated");
    auto after = store.stats();
    require(after.capacity == budget && after.allocated == slots &&
                after.resident + after.reserved == budget &&
                std::filesystem::file_size(fixture.directory / "payload.ring") == budget,
            "high-slot reuse changed the exact 2 GiB bound");
    store.detach(next_epoch);
    fixture.store.reset(); // Release the exclusive handle before the independent disk oracle.
    std::ifstream disk(fixture.directory / "payload.ring", std::ios::binary);
    require(bool(disk), "cannot reopen the closed 2 GiB payload for independent verification");
    disk.seekg(budget - block, std::ios::beg);
    disk.read(last_block.data(), block);
    require(disk.gcount() == block &&
                std::equal(replacement.end() - block, replacement.end(), last_block.begin()),
            "independent disk read found different bytes at the final 2 GiB extent");
}

void media_requires_verification_and_complete_blocks()
{
    Fixture fixture(single_file(2 * block, 2), 2 * block);
    auto& store = *fixture.store;
    auto epoch = store.attach();
    require(store.reserve({0}, {}), "reservation failed");
    auto bytes = payload(2 * block, 2);
    store.write(epoch, 0, 0, bytes.data(), block);
    std::vector<char> output(2 * block);
    rejects([&] { store.read(epoch, 0, 0, output.data(), 2 * block, false); },
            "peer/hash read accepted a missing non-pad block");
    rejects([&] { store.verify(epoch, 0); }, "hash-pass notification advertised an incomplete reservation");
    require(!store.present(0) && store.verified_bits().count() == 0,
            "rejected incomplete verification changed HAVE state");
    store.write(epoch, 0, block, bytes.data() + block, block);
    equals_piece(store, epoch, 0, bytes, false); // Peer disk reads can precede the external alert.
    rejects([&] { store.read(epoch, 0, 0, output.data(), block, true, true); },
            "media read exposed data before the hash-pass notification");
    auto actual_hash = store.hash(epoch, 0, {}, true);
    auto expected_hash = lt::hasher(lt::span<char const>{bytes.data(), static_cast<int>(bytes.size())}).final();
    require(actual_hash == expected_hash, "whole-piece v1 hash differs from expected payload hash");
    require(!store.present(0), "computing a hash must not imply hash comparison succeeded");
    store.verify(epoch, 0);
    equals_piece(store, epoch, 0, bytes);
    require(store.contiguous(0, 7, 2 * block) == 2 * block - 7, "contiguous verified range crosses a missing piece");
    require(store.available(0) == 2 * block, "available bytes include unverified or unallocated pieces");
    rejects([&] { store.write(epoch, 0, 0, bytes.data(), block); }, "verified bytes must not be overwritten");
    store.detach(epoch);
}

void unverified_complete_lists_fully_written_unverified_pieces()
{
    Fixture fixture(single_file(2 * block, 2), 4 * block);
    auto& store = *fixture.store;
    auto epoch = store.attach();
    require(store.reserve({0, 1}, {}), "reservation failed");
    auto first = payload(2 * block, 4), second = payload(2 * block, 5);
    store.write(epoch, 0, 0, first.data(), block);
    store.write(epoch, 0, block, first.data() + block, block);
    store.write(epoch, 1, 0, second.data(), block);
    require(store.unverified_complete() == std::vector<int>{0},
            "only the fully written unverified piece is complete");
    store.verify(epoch, 0);
    require(store.unverified_complete().empty(), "a verified piece is no longer listed");
    store.write(epoch, 1, block, second.data() + block, block);
    require(store.unverified_complete() == std::vector<int>{1},
            "the second piece is listed once its last block is written");
    store.detach(epoch);
}

void hash_failure_clears_all_availability()
{
    Fixture fixture(single_file(2 * block, 1), 2 * block);
    auto& store = *fixture.store;
    auto epoch = store.attach();
    store.reserve({0}, {});
    auto good = payload(2 * block, 3), bad = good;
    bad[block + 17] ^= 0x7f;
    write_piece(store, epoch, 0, bad);
    auto expected = lt::hasher(lt::span<char const>{good.data(), static_cast<int>(good.size())}).final();
    require(store.hash(epoch, 0, {}, true) != expected, "corruption was not detected by the piece hash");
    store.clear_piece(epoch, 0); // Upstream hash-failure callback.
    require(!store.present(0) && store.verified_bits().count() == 0 && store.available(0) == 0,
            "hash failure left advertised availability");
    std::vector<char> output(block);
    rejects([&] { store.read(epoch, 0, 0, output.data(), block, false); }, "clear retained old readable blocks");
    store.write(epoch, 0, 0, good.data(), block);
    rejects([&] { store.hash(epoch, 0, {}, true); }, "rewriting one block reused the cleared second block");
    store.write(epoch, 0, block, good.data() + block, block);
    require(store.hash(epoch, 0, {}, true) == expected, "correct redownload did not recover expected hash");
    store.verify(epoch, 0);
    equals_piece(store, epoch, 0, good);
    store.clear_piece(epoch, 0);
    require(store.verified_bits().count() == 0, "clearing verified bytes must also clear HAVE");
    store.detach(epoch);
}

void eviction_lifetime_stale_epoch_and_redownload()
{
    Fixture fixture(single_file(block, 5), 2 * block);
    auto& store = *fixture.store;
    auto first_epoch = store.attach();
    auto zero = payload(block, 4), pinned = payload(block, 5), two = payload(block, 6);
    store.reserve({0}, {1});
    write_piece(store, first_epoch, 0, zero);
    write_piece(store, first_epoch, 1, pinned);
    store.verify(first_epoch, 0);
    store.verify(first_epoch, 1);
    rejects([&] { store.attach(); }, "a replacement storage attached before lifetime drain");
    rejects([&] { store.retire_and_reserve({2}, {1}); }, "slots were reassigned while old storage was attached");
    require(store.stats().evicted_pieces == 0 && store.verified_bits().count() == 2,
            "rejected live eviction changed bytes or HAVE");
    store.detach(first_epoch);
    auto retained = store.retire_and_reserve({2}, {1});
    require(retained.count() == 1 && retained.get_bit(lt::piece_index_t(1)) &&
            !retained.get_bit(lt::piece_index_t(0)) && !retained.get_bit(lt::piece_index_t(2)),
            "resume HAVE must contain only retained verified pieces");
    auto second_epoch = store.attach();
    require(second_epoch > first_epoch, "storage generation did not advance");
    equals_piece(store, second_epoch, 1, pinned);
    std::vector<char> output(block, '\x5a');
    rejects([&] { store.read(first_epoch, 0, 0, output.data(), block, true, true); }, "old media lease read a reused slot");
    require(std::all_of(output.begin(), output.end(), [](char c) { return c == '\x5a'; }),
            "stale media read wrote output before rejecting the old epoch");
    rejects([&] { store.read(first_epoch, 1, 0, output.data(), block, false); }, "old peer upload lease was accepted");
    rejects([&] { store.write(first_epoch, 2, 0, zero.data(), block); }, "old write lease corrupted replacement bytes");
    rejects([&] { store.verify(first_epoch, 2); }, "old piece-finished epoch advertised a replacement slot");
    rejects([&] { store.read(second_epoch, 2, 0, output.data(), block, false); }, "new reservation exposed old slot bytes");
    require(!store.present(2) && !store.verified_bits().get_bit(lt::piece_index_t(2)), "stale verification created new HAVE");
    write_piece(store, second_epoch, 2, two);
    store.verify(second_epoch, 2);
    equals_piece(store, second_epoch, 2, two);
    store.detach(second_epoch);
    retained = store.retire_and_reserve({0}, {1});
    require(retained.count() == 1 && retained.get_bit(lt::piece_index_t(1)), "pinned bytes were not retained across wrap");
    auto third_epoch = store.attach();
    auto corrupt = zero;
    corrupt[17] ^= 0x7f;
    write_piece(store, third_epoch, 0, corrupt);
    require(store.hash(third_epoch, 0, {}, true) != lt::hasher(lt::span<char const>{zero.data(), block}).final(),
            "failed reacquisition was not detected by independent expected hash");
    store.clear_piece(third_epoch, 0);
    require(store.stats().redownloaded_pieces == 0, "failed hash consumed or counted an eviction ticket");
    write_piece(store, third_epoch, 0, zero);
    require(store.stats().redownloaded_pieces == 0, "unverified redownload was counted");
    require(store.verify(third_epoch, 0), "redownload verification was not recorded");
    require(!store.verify(third_epoch, 0), "duplicate hash-pass notification was counted twice");
    auto stats = store.stats();
    require(stats.evicted_pieces == 2 && stats.evicted_bytes == 2 * block &&
            stats.redownloaded_pieces == 1 && stats.redownloaded_bytes == block,
            "whole-piece eviction/redownload counters are not exact");
    require(stats.stale_media == 1 && stats.stale_upload >= 3, "rejected stale leases were not observable");
    equals_piece(store, third_epoch, 0, zero);
    store.clear_piece(third_epoch, 0);
    write_piece(store, third_epoch, 0, zero);
    store.verify(third_epoch, 0);
    require(store.stats().redownloaded_pieces == 1 && store.stats().redownloaded_bytes == block,
            "clear/reverify without a new eviction reused an already consumed ticket");
    store.detach(third_epoch);
    store.retire_and_reserve({3}, {1});
    auto fourth_epoch = store.attach();
    auto three = payload(block, 10);
    write_piece(store, fourth_epoch, 3, three);
    store.verify(fourth_epoch, 3);
    store.detach(fourth_epoch);
    store.retire_and_reserve({0}, {1});
    auto fifth_epoch = store.attach();
    write_piece(store, fifth_epoch, 0, zero);
    store.verify(fifth_epoch, 0);
    require(store.stats().redownloaded_pieces == 2 && store.stats().redownloaded_bytes == 2 * block,
            "a second committed eviction failed to issue a fresh reacquisition ticket");
    require(fixture.events.size() == 4, "each committed eviction must produce exactly one event");
    for (auto const& event : fixture.events)
        require(event.first == "eviction_commit" && event.second.find("\"active_storage\":0") != std::string::npos &&
                event.second.find("\"engine_have_after\":false") != std::string::npos,
                "eviction event does not prove storage drain and HAVE removal");
    store.detach(fifth_epoch);
}

void cancellation_and_partial_retirement_are_transactional()
{
    Fixture fixture(single_file(2 * block, 4), 4 * block);
    auto& store = *fixture.store;
    auto epoch = store.attach();
    store.reserve({0}, {1});
    auto bytes = payload(2 * block, 7);
    write_piece(store, epoch, 0, bytes);
    store.verify(epoch, 0);
    store.write(epoch, 1, 0, bytes.data(), block);
    auto before = store.stats();
    std::atomic<bool> canceled{false};
    std::thread canceler([&] { std::this_thread::sleep_for(std::chrono::milliseconds(20)); canceled = true; });
    auto started = std::chrono::steady_clock::now();
    bool drained = store.wait_detached(std::chrono::seconds(2), [&] { return canceled.load(); });
    canceler.join();
    require(!drained && std::chrono::steady_clock::now() - started < std::chrono::seconds(1),
            "lifetime wait did not honor cancellation promptly");
    require(store.stats().active_storages == 1 && store.stats().allocated == before.allocated &&
            store.stats().resident == before.resident && store.stats().evicted_pieces == 0,
            "canceled lifetime wait mutated live storage");
    store.detach(epoch);
    require(store.wait_detached(std::chrono::milliseconds(0), [] { return false; }), "drained storage did not signal completion");
    rejects([&] { store.retire_and_reserve({0, 2}, {3}); }, "invalid retirement capacity was accepted");
    require(store.stats().allocated == before.allocated && store.stats().reserved == before.reserved &&
            store.verified_bits().count() == 1, "failed retirement discarded partial state before validating capacity");
    auto retained = store.retire_and_reserve({1}, {0});
    require(retained.count() == 1 && retained.get_bit(lt::piece_index_t(0)), "partial piece entered resume HAVE");
    auto partial = store.unfinished_snapshot();
    require(partial.pieces.size() == 1 && partial.pieces.at(lt::piece_index_t(1)).size() == 2 &&
            partial.pieces.at(lt::piece_index_t(1)).count() == 1 && partial.blocks == 1 && partial.bytes == block,
            "wanted partial block was not retained accurately across retirement");
    store.validate_resume(retained, partial.pieces, false);
    auto next_epoch = store.attach();
    std::vector<char> output(block);
    store.read(next_epoch, 1, 0, output.data(), block, false);
    require(std::equal(output.begin(), output.end(), bytes.begin()), "retained partial block bytes changed");
    rejects([&] { store.read(next_epoch, 1, block, output.data(), block, false); }, "missing block became available after retirement");
    rejects([&] { store.read(next_epoch, 1, 0, output.data(), block, true, true); }, "partial resume weakened the media verification gate");
    equals_piece(store, next_epoch, 0, bytes);
    require(store.stats().evicted_pieces == 0, "partial retention was counted as a verified eviction");
    store.write(next_epoch, 1, block, bytes.data() + block, block);
    require(store.hash(next_epoch, 1, {}, true) == lt::hasher(lt::span<char const>{bytes.data(), int(bytes.size())}).final(),
            "retained and newly completed blocks did not hash to the original piece");
    store.verify(next_epoch, 1);
    equals_piece(store, next_epoch, 1, bytes);
    store.detach(next_epoch);
}

void retirement_retains_only_wanted_partials_and_rehashes_complete_bytes()
{
    Fixture fixture(single_file(2 * block, 5), 6 * block);
    auto& store = *fixture.store;
    auto epoch = store.attach();
    store.reserve({0, 1}, {2});
    auto wanted = payload(2 * block, 21), unwanted = payload(2 * block, 22), pinned = payload(2 * block, 23);
    write_piece(store, epoch, 0, wanted); // Fully written, but no successful hash notification yet.
    store.write(epoch, 1, 0, unwanted.data(), block);
    store.write(epoch, 2, block, pinned.data() + block, block);
    store.detach(epoch);
    auto have = store.retire_and_reserve({0, 3}, {2});
    auto partial = store.unfinished_snapshot();
    require(have.count() == 0 && partial.pieces.size() == 2 && partial.blocks == 3 && partial.bytes == 3 * block,
            "partial retention lost pinned blocks or retained unwanted blocks");
    require(!partial.pieces.count(lt::piece_index_t(1)) && !partial.pieces.count(lt::piece_index_t(3)),
            "evicted or freshly reserved bytes became an unfinished resume claim");
    store.validate_resume(have, partial.pieces, false);
    epoch = store.attach();
    std::vector<char> output(block);
    rejects([&] { store.read(epoch, 0, 0, output.data(), block, true, true); }, "complete-unverified bytes became media-ready");
    rejects([&] { store.read(epoch, 3, 0, output.data(), block, false); }, "reused slot exposed discarded partial bytes");
    require(store.hash(epoch, 0, {}, true) == lt::hasher(lt::span<char const>{wanted.data(), int(wanted.size())}).final(),
            "complete-unverified retained piece changed");
    store.verify(epoch, 0);
    require(!store.unfinished_snapshot().pieces.count(lt::piece_index_t(0)), "verified piece remained in unfinished snapshot");
    equals_piece(store, epoch, 0, wanted);
    store.clear_piece(epoch, 2);
    require(store.unfinished_snapshot().pieces.empty(), "cleared partial blocks survived into a later resume");
    store.detach(epoch);
}

void resume_claims_match_real_storage_and_exact_bitmap_dimensions()
{
    Fixture fixture(single_file(2 * block, 3), 4 * block);
    auto& store = *fixture.store;
    auto epoch = store.attach();
    store.reserve({0, 1}, {});
    auto bytes = payload(2 * block, 24);
    write_piece(store, epoch, 0, bytes);
    store.verify(epoch, 0);
    store.write(epoch, 1, 0, bytes.data(), block);
    auto have = store.verified_bits();
    auto partial = store.unfinished_snapshot().pieces;
    store.validate_resume({}, {}, false); // Fresh torrents have no resume maps.
    store.validate_resume(have, partial, false);
    rejects([&] { store.validate_resume(have, partial, true); }, "seed mode bypassed bounded validation");
    rejects([&] { store.validate_resume(lt::typed_bitfield<lt::piece_index_t>(2, false), {}, false); },
            "short nonempty HAVE bitmap accepted");
    rejects([&] { store.validate_resume(lt::typed_bitfield<lt::piece_index_t>(4, false), {}, false); },
            "oversized HAVE bitmap accepted");
    auto absent_have = have;
    absent_have.set_bit(lt::piece_index_t(1));
    rejects([&] { store.validate_resume(absent_have, partial, false); }, "partial data accepted as verified HAVE");
    for (int count : {0, 1, 3})
    {
        auto invalid = partial;
        invalid[lt::piece_index_t(1)] = lt::bitfield(count, false);
        rejects([&] { store.validate_resume(have, invalid, false); }, "incorrect unfinished bitmap dimension accepted");
    }
    auto missing = partial;
    missing[lt::piece_index_t(1)].set_bit(1);
    rejects([&] { store.validate_resume(have, missing, false); }, "unwritten block accepted in resume");
    for (int index : {-1, 3})
    {
        auto invalid = partial;
        invalid.emplace(lt::piece_index_t(index), lt::bitfield(2, false));
        rejects([&] { store.validate_resume(have, invalid, false); }, "out-of-range unfinished piece accepted");
    }
    auto conflict = partial;
    conflict.emplace(lt::piece_index_t(0), lt::bitfield(2, true));
    rejects([&] { store.validate_resume(have, conflict, false); }, "verified/unfinished conflict accepted");
    auto empty = partial;
    empty.emplace(lt::piece_index_t(2), lt::bitfield(2, false));
    store.validate_resume(have, empty, false); // A correctly sized all-clear entry claims no bytes.
    store.validate_resume(have, partial, false); // Rejections must not mutate storage.
    require(store.unfinished_snapshot().blocks == 1 && store.verified_bits().count() == 1,
            "rejected resume changed physical or verified availability");
    store.detach(epoch);
}

void pure_v2_short_blocks_and_hybrid_pad_hashes()
{
    lt::file_storage files;
    files.set_piece_length(block);
    files.add_file("fixture/short.bin", 3);
    files.add_file("fixture/.pad/16381", block - 3, lt::file_storage::flag_pad_file);
    files.add_file("fixture/next.bin", block);
    files.set_num_pieces(2);
    Fixture fixture(files, 2 * block);
    auto& store = *fixture.store;
    auto epoch = store.attach();
    store.reserve({0, 1}, {});
    std::array<char, 3> short_data{{'a', 'b', 'c'}};
    rejects([&] { store.write(epoch, 0, 0, short_data.data(), 2); }, "short write omitted a real file byte");
    store.write(epoch, 0, 0, short_data.data(), static_cast<int>(short_data.size()));
    std::vector<char> padded(block, 0);
    std::copy(short_data.begin(), short_data.end(), padded.begin());
    std::array<lt::sha256_hash, 1> hashes;
    auto v1 = store.hash(epoch, 0, lt::span<lt::sha256_hash>{hashes.data(), 1}, true);
    require(v1 == lt::hasher(lt::span<char const>{padded.data(), block}).final(),
            "hybrid v1 hash did not synthesize zero alignment padding");
    auto v2 = lt::hasher256(lt::span<char const>{short_data.data(), 3}).final();
    require(hashes[0] == v2 && store.hash2(epoch, 0, 0) == v2,
            "v2 hash incorrectly included alignment padding");
    store.verify(epoch, 0);
    equals_piece(store, epoch, 0, padded);
    require(store.available(0) == 3 && store.available(2) == 0,
            "padding inflated file availability or leaked into the next file");
    auto next = payload(block, 8);
    rejects([&] { store.write(epoch, 1, 0, next.data(), block - 1); },
            "short non-pad block was accepted as complete");
    write_piece(store, epoch, 1, next);
    store.verify(epoch, 1);
    equals_piece(store, epoch, 1, next);
    store.detach(epoch);
}

void partial_resume_excludes_padding_and_preserves_last_short_block()
{
    lt::file_storage files;
    files.set_piece_length(2 * block);
    files.add_file("fixture/a.bin", 3);
    files.add_file("fixture/.pad/alignment", 2 * block - 3, lt::file_storage::flag_pad_file);
    files.add_file("fixture/z.bin", 7);
    files.set_num_pieces(2);
    Fixture fixture(files, 4 * block);
    auto& store = *fixture.store;
    auto epoch = store.attach();
    store.reserve({0, 1}, {});
    auto bytes = payload(7, 25);
    store.write(epoch, 0, 0, bytes.data(), 3);
    std::vector<char> padding(block, 0);
    store.write(epoch, 0, block, padding.data(), block);
    store.write(epoch, 1, 0, bytes.data(), 7);
    store.detach(epoch);
    auto have = store.retire_and_reserve({0}, {1});
    auto partial = store.unfinished_snapshot();
    require(have.count() == 0 && partial.pieces.size() == 2 && partial.blocks == 2 && partial.bytes == 10,
            "resume diagnostics count padding as retained real bytes");
    require(partial.pieces.at(lt::piece_index_t(0)).size() == 2 &&
            partial.pieces.at(lt::piece_index_t(0)).get_bit(0) && !partial.pieces.at(lt::piece_index_t(0)).get_bit(1) &&
            partial.pieces.at(lt::piece_index_t(1)).size() == 1 && partial.pieces.at(lt::piece_index_t(1)).get_bit(0),
            "resume block dimensions or short-block mask are incorrect");
    store.validate_resume(have, partial.pieces, false);
    auto padded = partial.pieces;
    padded[lt::piece_index_t(0)].set_bit(1);
    rejects([&] { store.validate_resume(have, padded, false); }, "virtual padding accepted as physical partial bytes");
    epoch = store.attach();
    std::vector<char> expected(2 * block, 0);
    std::copy(bytes.begin(), bytes.begin() + 3, expected.begin());
    require(store.hash(epoch, 0, {}, true) == lt::hasher(lt::span<char const>{expected.data(), int(expected.size())}).final(),
            "retained short-block/padding v1 hash changed");
    require(store.hash2(epoch, 0, 0) == lt::hasher256(lt::span<char const>{bytes.data(), 3}).final(),
            "retained short-block v2 hash includes padding");
    require(store.hash(epoch, 1, {}, true) == lt::hasher(lt::span<char const>{bytes.data(), 7}).final(),
            "last short piece retained wrong bytes");
    store.verify(epoch, 0);
    store.verify(epoch, 1);
    require(store.unfinished_snapshot().pieces.empty(), "verified short pieces remained in unfinished snapshot");
    store.detach(epoch);
}

void final_short_piece_and_bounds()
{
    lt::file_storage files;
    files.set_piece_length(block);
    files.add_file("fixture/end.bin", block + 7);
    files.set_num_pieces(2);
    Fixture fixture(files, 2 * block);
    auto& store = *fixture.store;
    auto epoch = store.attach();
    store.reserve({1}, {});
    auto bytes = payload(7, 9);
    store.write(epoch, 1, 0, bytes.data(), 7);
    require(store.hash(epoch, 1, {}, true) == lt::hasher(lt::span<char const>{bytes.data(), 7}).final(),
            "last short piece was padded before its v1 hash");
    store.verify(epoch, 1);
    equals_piece(store, epoch, 1, bytes);
    std::array<char, 8> output{};
    rejects([&] { store.read(epoch, 1, 0, output.data(), 8, true); }, "read crossed final piece bounds");
    require(store.contiguous(0, block + 2, 100) == 5 && store.available(0) == 7,
            "final-piece availability exceeded the file length");
    store.detach(epoch);
}

void unreserved_pad_only_peer_reads_are_virtual_zeros()
{
    lt::file_storage files;
    files.set_piece_length(block);
    files.add_file("fixture/first.bin", 1);
    files.add_file("fixture/.pad/two-pieces", 2 * block - 1, lt::file_storage::flag_pad_file);
    files.add_file("fixture/last.bin", block);
    files.set_num_pieces(3);
    Fixture fixture(files, block);
    auto& store = *fixture.store;
    auto epoch = store.attach();
    std::vector<char> output(block, '\x5a');
    // libtorrent marks wholly padded pieces HAVE without downloading or
    // reserving them. This is the exact unverified-only peer disk-read path.
    store.read(epoch, 1, 0, output.data(), block, false, false);
    require(std::all_of(output.begin(), output.end(), [](char c) { return c == 0; }),
            "unreserved pad-only peer read did not synthesize zero bytes");
    auto stats = store.stats();
    require(stats.allocated == 0 && stats.resident == 0 && stats.reserved == 0 &&
            store.verified_bits().count() == 0, "virtual padding consumed cache slots or advertised real storage");
    rejects([&] { store.read(epoch, 0, 0, output.data(), block, false, false); },
            "virtual padding bypass exposed a missing real byte in a mixed piece");
    rejects([&] { store.read(epoch, 1, 0, output.data(), block, true, true); },
            "virtual peer padding weakened the verified-only media gate");
    store.detach(epoch);
    auto next_epoch = store.attach();
    std::fill(output.begin(), output.end(), '\x5a');
    rejects([&] { store.read(epoch, 1, 0, output.data(), block, false, false); },
            "virtual padding bypass accepted a stale peer storage epoch");
    require(std::all_of(output.begin(), output.end(), [](char c) { return c == '\x5a'; }),
            "stale virtual padding read wrote output before epoch rejection");
    require(store.stats().allocated == 0 && store.stats().stale_upload == 1,
            "stale padding rejection changed reservation state or lacked diagnostics");
    store.detach(next_epoch);
}

void interleaved_forward_regions_preserve_future_reuse()
{
    // Device trace geometry: two forward scans about 420 MiB apart. The far
    // scan has read the middle of the file once, but the near scan still needs
    // that data. Its later reads make the already-consumed prefix newer in LRU.
    constexpr int piece_bytes = 2 * 1024 * 1024;
    constexpr std::int64_t budget = 700LL * 1024 * 1024;
    Fixture fixture(single_file(piece_bytes, 1004), budget);
    auto& store = *fixture.store;
    auto epoch = store.attach();
    std::set<int> occupied, pins{0, 1, 2, 3, 1000, 1001, 1002, 1003};
    for (int p = 0; p <= 345; ++p) occupied.insert(p);
    occupied.insert(1000); occupied.insert(1001); occupied.insert(1002); occupied.insert(1003);
    require(store.reserve(occupied, pins), "700 MiB trace initial reservation failed");
    for (int p : occupied)
    {
        auto bytes = payload(piece_bytes, p);
        write_piece(store, epoch, p, bytes);
        require(store.hash(epoch, p, {}, true) == lt::hasher(lt::span<char const>{bytes.data(), piece_bytes}).final(),
                "trace initial whole-piece hash mismatch");
        store.verify(epoch, p);
    }
    std::set<int> near_window;
    for (int p = 46; p <= 140; ++p) near_window.insert(p);
    require(store.reserve(near_window, pins), "trace near scan retouch failed");
    // Both 64 MiB windows fit. 109 is the near read frontier, 316 the far one.
    std::set<int> far_window;
    for (int p = 316; p <= 347; ++p) far_window.insert(p);
    require(!store.reserve(far_window, pins), "trace should require one detached retirement");
    nt::ReadWaitTracker reads;
    reads.begin(1, 0, std::int64_t(315) * piece_bytes);
    reads.completed(1, 0, std::int64_t(315) * piece_bytes, std::int64_t(316) * piece_bytes, piece_bytes);
    reads.end(1);
    reads.begin(2, 0, std::int64_t(108) * piece_bytes);
    reads.completed(2, 0, std::int64_t(108) * piece_bytes, std::int64_t(109) * piece_bytes, piece_bytes);
    reads.end(2);
    require(reads.eviction_floor(0) == 109, "interleaved read regions did not retain the near frontier");
    store.detach(epoch);
    auto retained = store.retire_and_reserve(far_window, pins, reads.eviction_floor(0));
    epoch = store.attach();
    int future_evicted = 0, past_retained = 0;
    for (int p = 141; p <= 187; ++p) if (!store.present(p)) ++future_evicted;
    for (int p = 46; p <= 108; ++p) if (store.present(p)) ++past_retained;
    std::cout << "INTERLEAVED_ORACLE budget_bytes=" << budget << " piece_bytes=" << piece_bytes
              << " near_frontier=109 far_frontier=316 future_evicted=" << future_evicted
              << " consumed_prefix_retained=" << past_retained << '\n';
    // Correct bytes are a separate oracle from the cache reuse assertion.
    for (int p : occupied)
        if (store.present(p))
        {
            auto expected = payload(piece_bytes, p);
            require(store.hash(epoch, p, {}, true) == lt::hasher(lt::span<char const>{expected.data(), piece_bytes}).final(),
                    "retirement corrupted a retained verified piece");
        }
    require(store.stats().allocated <= 350 && store.stats().capacity == budget &&
            std::filesystem::file_size(fixture.directory / "payload.ring") == budget,
            "interleaved trace exceeded the 700 MiB bound");
    if (future_evicted == 0)
        for (int p = 141; p <= 187; ++p) equals_piece(store, epoch, p, payload(piece_bytes, p));
    store.detach(epoch);
    require(future_evicted == 0, "interleaved reuse regression: future near-scan pieces evicted while consumed prefix remains");
    for (int p = 4; p <= 92; ++p)
        require(!retained.get_bit(lt::piece_index_t(p)), "retirement did not choose the independently expected consumed-prefix victim set");
}

void eviction_floor_falls_back_without_extra_reservations()
{
    for (int floor : {-1, 0, 1, 32})
    {
        Fixture fixture(single_file(block, 32), 8 * block);
        auto& store = *fixture.store;
        auto epoch = store.attach();
        store.reserve({0, 1, 2, 3, 4, 5, 6, 7}, {0});
        for (int p = 0; p < 8; ++p)
        {
            write_piece(store, epoch, p, payload(block, p));
            store.verify(epoch, p);
        }
        require(!store.reserve({8}, {0}), "full small cache unexpectedly had free capacity");
        store.detach(epoch);
        auto bits = store.retire_and_reserve({8}, {0}, floor);
        epoch = store.attach();
        require(store.stats().allocated <= 8 && bits.get_bit(lt::piece_index_t(0)),
                "eviction preference changed the hard bound or pin protection");
        require(!bits.get_bit(lt::piece_index_t(1)) && !bits.get_bit(lt::piece_index_t(2)) &&
                !bits.get_bit(lt::piece_index_t(3)) && bits.get_bit(lt::piece_index_t(4)),
                "absent/exhausted eviction preference did not fall back to existing LRU");
        write_piece(store, epoch, 8, payload(block, 8));
        store.verify(epoch, 8);
        equals_piece(store, epoch, 8, payload(block, 8));
        store.detach(epoch);
    }
}
void eviction_prefers_floor_then_least_recently_used()
{
    // floor -1: pure LRU after reading 1 and 2. floor 3: pieces 1 and 2 are
    // behind the consumer and go first even though they were just read.
    struct Case { int floor; std::array<int, 3> evicted; };
    for (auto const& expected : {Case{-1, {3, 4, 5}}, Case{3, {1, 2, 3}}})
    {
        Fixture fixture(single_file(block, 32), 8 * block);
        auto& store = *fixture.store;
        auto epoch = store.attach();
        store.reserve({0, 1, 2, 3, 4, 5, 6, 7}, {0});
        for (int p = 0; p < 8; ++p)
        {
            write_piece(store, epoch, p, payload(block, p));
            store.verify(epoch, p);
        }
        equals_piece(store, epoch, 1, payload(block, 1));
        equals_piece(store, epoch, 2, payload(block, 2));
        store.detach(epoch);
        auto bits = store.retire_and_reserve({8}, {0}, expected.floor);
        for (int p = 0; p < 8; ++p)
        {
            bool const evicted = std::find(expected.evicted.begin(), expected.evicted.end(), p) !=
                                 expected.evicted.end();
            require(bits.get_bit(lt::piece_index_t(p)) != evicted,
                    "eviction did not rank behind-floor pieces first, then least recently used");
        }
    }
}
} // namespace

int main(int argc, char** argv)
{
    struct Test { char const* name; void (*run)(); };
    Test const tests[] = {
        {"capacity_and_transactional_reservation", capacity_and_transactional_reservation},
        {"supported_payload_budgets_and_upper_bound", supported_payload_budgets_and_upper_bound},
        {"two_gib_last_slot_boundary_and_eviction_reuse", two_gib_last_slot_boundary_and_eviction_reuse},
        {"media_requires_verification_and_complete_blocks", media_requires_verification_and_complete_blocks},
        {"unverified_complete_lists_fully_written_unverified_pieces", unverified_complete_lists_fully_written_unverified_pieces},
        {"hash_failure_clears_all_availability", hash_failure_clears_all_availability},
        {"eviction_lifetime_stale_epoch_and_redownload", eviction_lifetime_stale_epoch_and_redownload},
        {"cancellation_and_partial_retirement_are_transactional", cancellation_and_partial_retirement_are_transactional},
        {"retirement_retains_only_wanted_partials_and_rehashes_complete_bytes", retirement_retains_only_wanted_partials_and_rehashes_complete_bytes},
        {"resume_claims_match_real_storage_and_exact_bitmap_dimensions", resume_claims_match_real_storage_and_exact_bitmap_dimensions},
        {"pure_v2_short_blocks_and_hybrid_pad_hashes", pure_v2_short_blocks_and_hybrid_pad_hashes},
        {"partial_resume_excludes_padding_and_preserves_last_short_block", partial_resume_excludes_padding_and_preserves_last_short_block},
        {"final_short_piece_and_bounds", final_short_piece_and_bounds},
        {"unreserved_pad_only_peer_reads_are_virtual_zeros", unreserved_pad_only_peer_reads_are_virtual_zeros},
        {"interleaved_forward_regions_preserve_future_reuse", interleaved_forward_regions_preserve_future_reuse},
        {"eviction_floor_falls_back_without_extra_reservations", eviction_floor_falls_back_without_extra_reservations},
        {"eviction_prefers_floor_then_least_recently_used", eviction_prefers_floor_then_least_recently_used},
    };
    int failures = 0, executed = 0;
    for (auto const& test : tests)
    {
        if (argc > 1 && std::string(argv[1]) != test.name) continue;
        ++executed;
        try { test.run(); std::cout << "PASS " << test.name << '\n'; }
        catch (std::exception const& error) { ++failures; std::cerr << "FAIL " << test.name << ": " << error.what() << '\n'; }
        catch (...) { ++failures; std::cerr << "FAIL " << test.name << ": unknown exception\n"; }
    }
    std::cout << "BoundedStore: " << (executed - failures) << " passed, " << failures << " failed\n";
    return failures == 0 && executed > 0 ? 0 : 1;
}
