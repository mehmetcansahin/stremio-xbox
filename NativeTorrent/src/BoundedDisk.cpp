#include "BoundedDisk.hpp"
#include <boost/asio/post.hpp>
#include <libtorrent/peer_request.hpp>
#include <libtorrent/torrent_flags.hpp>

namespace nt
{
namespace
{
lt::storage_error failure(lt::operation_t op)
{
    return lt::storage_error(make_error_code(boost::system::errc::io_error), op);
}
lt::storage_error unsupported()
{
    return lt::storage_error(make_error_code(boost::system::errc::operation_not_supported),
                             lt::operation_t::file_write);
}
void trace_event(std::shared_ptr<ReadTrace> const& trace, ReadTrace::Stage stage,
                 std::uint64_t generation, int piece, int block, int bytes, std::uint64_t ticket) noexcept
{
    if (!trace) return;
    try { trace->record(stage, generation, piece, block, bytes, 0, ticket); }
    catch (...) { }
}
} // namespace
BoundedDisk::BoundedDisk(lt::io_context &io, std::shared_ptr<BoundedStore> store, std::shared_ptr<ReadTrace> trace)
    : io_(io), store_(std::move(store)), trace_(std::move(trace)),
      work_(boost::asio::make_work_guard(io)), worker_([this] { loop(); })
{
}
BoundedDisk::~BoundedDisk()
{
    abort(true);
}
BoundedDisk::Lifetime BoundedDisk::lifetime(lt::storage_index_t s) const
{
    return lives_.at(s);
}
lt::storage_holder BoundedDisk::new_torrent(lt::storage_params const &p, std::shared_ptr<void> const &owner)
{
    store_->configure(p.files);
    auto e = store_->attach();
    auto s = lt::storage_index_t(next_++);
    lives_.emplace(s, Lifetime{e, owner});
    return {s, *this};
}
void BoundedDisk::remove_torrent(lt::storage_index_t s)
{
    auto life = lifetime(s);
    lives_.erase(s);
    store_->detach(life.epoch);
    if (abort_requested_ && lives_.empty())
    {
        {
            std::lock_guard<std::mutex> l(mutex_);
            stop_ = true;
        }
        wake_.notify_all();
    }
}
void BoundedDisk::enqueue(std::function<void()> f, std::size_t bytes)
{
    {
        std::lock_guard<std::mutex> l(mutex_);
        queue_.push_back(Job{std::move(f), bytes});
        queued_bytes_ += bytes;
    }
    wake_.notify_one();
}
void BoundedDisk::loop()
{
    for (;;)
    {
        Job j;
        {
            std::unique_lock<std::mutex> l(mutex_);
            wake_.wait(l, [&] { return stop_ || !queue_.empty(); });
            if (queue_.empty() && stop_)
                break;
            j = std::move(queue_.front());
            queue_.pop_front();
        }
        j.run();
        std::vector<std::weak_ptr<lt::disk_observer>> observers;
        {
            std::lock_guard<std::mutex> l(mutex_);
            queued_bytes_ -= j.bytes;
            if (queued_bytes_ < 2 * 1024 * 1024)
                observers.swap(observers_);
        }
        if (!observers.empty())
            boost::asio::post(io_, [observers = std::move(observers)] {
                for (auto const &o : observers)
                    if (auto p = o.lock())
                        p->on_disk();
            });
    }
    work_.reset();
}
void BoundedDisk::abort(bool wait)
{
    // Keep the executor alive until callbacks release the last torrent owner.
    // Stopping at abort(false) can strand the final storage-release callback.
    abort_requested_ = true;
    if (wait || lives_.empty())
    {
        {
            std::lock_guard<std::mutex> l(mutex_);
            stop_ = true;
        }
        wake_.notify_all();
    }
    if (wait && worker_.joinable())
        worker_.join();
}
void BoundedDisk::async_read(lt::storage_index_t s, lt::peer_request const &r,
                             std::function<void(lt::disk_buffer_holder, lt::storage_error const &)> h,
                             lt::disk_job_flags_t)
{
    auto life = lifetime(s);
    auto owner = life.owner.lock();
    enqueue([this, life, owner, r, h = std::move(h)] {
        // libtorrent authorizes peer requests only after its own piece hash
        // passes. Its HAVE may precede our asynchronous piece-finished alert.
        // Require this storage generation and complete non-pad blocks here;
        // application media reads additionally require our verified marker.
        lt::storage_error ec;
        char *b = nullptr;
        try
        {
            b = new char[r.length];
            store_->read(life.epoch, static_cast<int>(r.piece), r.start, b, r.length, false);
        }
        catch (...)
        {
            delete[] b;
            b = nullptr;
            ec = failure(lt::operation_t::file_read);
        }
        boost::asio::post(io_, [this, owner, b, ec, h] { h(lt::disk_buffer_holder(*this, b), ec); });
    });
}
bool BoundedDisk::async_write(lt::storage_index_t s, lt::peer_request const &r, char const *p,
                              std::shared_ptr<lt::disk_observer> o, std::function<void(lt::storage_error const &)> h,
                              lt::disk_job_flags_t)
{
    auto life = lifetime(s);
    auto owner = life.owner.lock();
    {
        std::lock_guard<std::mutex> l(mutex_);
        if (queued_bytes_ + r.length > 8 * 1024 * 1024)
        {
            boost::asio::post(io_, [owner, h] { h(failure(lt::operation_t::file_write)); });
            return false;
        }
    }
    std::vector<char> copy(p, p + r.length);
    auto const ticket = trace_ ? trace_->stamp() : 0;
    trace_event(trace_, ReadTrace::Stage::disk_write_queued, life.epoch, static_cast<int>(r.piece),
                r.start / lt::default_block_size, r.length, ticket);
    enqueue(
        [this, life, owner, r, ticket, copy = std::move(copy), h = std::move(h)] {
            trace_event(trace_, ReadTrace::Stage::disk_write_started, life.epoch, static_cast<int>(r.piece),
                        r.start / lt::default_block_size, r.length, ticket);
            lt::storage_error ec;
            try
            {
                store_->write(life.epoch, static_cast<int>(r.piece), r.start, copy.data(), r.length);
            }
            catch (...)
            {
                ec = failure(lt::operation_t::file_write);
            }
            trace_event(trace_, ReadTrace::Stage::disk_write_finished, life.epoch, static_cast<int>(r.piece),
                        r.start / lt::default_block_size, ec ? 0 : r.length, ticket);
            boost::asio::post(io_, [trace = trace_, owner, h, ec, life, r, ticket] {
                trace_event(trace, ReadTrace::Stage::disk_write_callback, life.epoch, static_cast<int>(r.piece),
                            r.start / lt::default_block_size, ec ? 0 : r.length, ticket);
                h(ec);
            });
        },
        r.length);
    std::lock_guard<std::mutex> l(mutex_);
    bool full = queued_bytes_ >= 4 * 1024 * 1024;
    if (full)
        observers_.push_back(o);
    return full;
}
void BoundedDisk::async_hash(lt::storage_index_t s, lt::piece_index_t p, lt::span<lt::sha256_hash> v2,
                             lt::disk_job_flags_t flags,
                             std::function<void(lt::piece_index_t, lt::sha1_hash const &, lt::storage_error const &)> h)
{
    auto life = lifetime(s);
    auto owner = life.owner.lock();
    auto const ticket = trace_ ? trace_->stamp() : 0;
    trace_event(trace_, ReadTrace::Stage::hash_queued, life.epoch, static_cast<int>(p), -1, 0, ticket);
    enqueue([this, life, owner, p, v2, flags, ticket, h = std::move(h)] {
        trace_event(trace_, ReadTrace::Stage::hash_started, life.epoch, static_cast<int>(p), -1, 0, ticket);
        lt::storage_error ec;
        lt::sha1_hash hash;
        try
        {
            hash = store_->hash(life.epoch, static_cast<int>(p), v2, bool(flags & lt::disk_interface::v1_hash));
        }
        catch (...)
        {
            ec = failure(lt::operation_t::file_read);
        }
        trace_event(trace_, ReadTrace::Stage::hash_finished, life.epoch, static_cast<int>(p), -1, 0, ticket);
        boost::asio::post(io_, [trace = trace_, owner, h, ec, p, hash, life, ticket] {
            trace_event(trace, ReadTrace::Stage::hash_callback, life.epoch, static_cast<int>(p), -1, 0, ticket);
            h(p, hash, ec);
        });
    });
}
void BoundedDisk::async_hash2(
    lt::storage_index_t s, lt::piece_index_t p, int offset, lt::disk_job_flags_t,
    std::function<void(lt::piece_index_t, lt::sha256_hash const &, lt::storage_error const &)> h)
{
    auto life = lifetime(s);
    auto owner = life.owner.lock();
    auto const ticket = trace_ ? trace_->stamp() : 0;
    trace_event(trace_, ReadTrace::Stage::hash_queued, life.epoch, static_cast<int>(p),
                offset / lt::default_block_size, 0, ticket);
    enqueue([this, life, owner, p, offset, ticket, h = std::move(h)] {
        trace_event(trace_, ReadTrace::Stage::hash_started, life.epoch, static_cast<int>(p),
                    offset / lt::default_block_size, 0, ticket);
        lt::storage_error ec;
        lt::sha256_hash hash;
        try
        {
            hash = store_->hash2(life.epoch, static_cast<int>(p), offset);
        }
        catch (...)
        {
            ec = failure(lt::operation_t::file_read);
        }
        trace_event(trace_, ReadTrace::Stage::hash_finished, life.epoch, static_cast<int>(p),
                    offset / lt::default_block_size, 0, ticket);
        boost::asio::post(io_, [trace = trace_, owner, h, p, hash, ec, life, offset, ticket] {
            trace_event(trace, ReadTrace::Stage::hash_callback, life.epoch, static_cast<int>(p),
                        offset / lt::default_block_size, 0, ticket);
            h(p, hash, ec);
        });
    });
}
void BoundedDisk::async_check_files(lt::storage_index_t s, lt::add_torrent_params const *resume,
                                    lt::aux::vector<std::string, lt::file_index_t>,
                                    std::function<void(lt::status_t, lt::storage_error const &)> h)
{
    auto life = lifetime(s);
    auto owner = life.owner.lock();
    auto bits = resume ? resume->have_pieces : lt::typed_bitfield<lt::piece_index_t>{};
    std::map<lt::piece_index_t, lt::bitfield> unfinished;
    if (resume)
        unfinished = resume->unfinished_pieces;
    bool seed = resume && bool(resume->flags & lt::torrent_flags::seed_mode);
    enqueue([this, owner, bits, unfinished = std::move(unfinished), seed, h] {
        lt::storage_error ec;
        try
        {
            store_->validate_resume(bits, unfinished, seed);
        }
        catch (...)
        {
            ec = failure(lt::operation_t::file_read);
        }
        boost::asio::post(io_, [owner, h, ec] { h(ec ? lt::disk_status::fatal_disk_error : lt::status_t{}, ec); });
    });
}
void BoundedDisk::async_release_files(lt::storage_index_t s, std::function<void()> h)
{
    auto owner = lifetime(s).owner.lock();
    enqueue([this, owner, h] {
        try
        {
            store_->flush();
        }
        catch (...)
        {
            store_->record_failure("Payload flush failed during disk release");
        }
        boost::asio::post(io_, [owner, h] {
            if (h)
                h();
        });
    });
}
void BoundedDisk::async_stop_torrent(lt::storage_index_t s, std::function<void()> h)
{
    async_release_files(s, std::move(h));
}
void BoundedDisk::async_clear_piece(lt::storage_index_t s, lt::piece_index_t p,
                                    std::function<void(lt::piece_index_t)> h)
{
    auto life = lifetime(s);
    auto owner = life.owner.lock();
    enqueue([this, life, owner, p, h] {
        try
        {
            store_->clear_piece(life.epoch, static_cast<int>(p));
        }
        catch (...)
        {
            store_->record_failure("Piece reset failed during disk callback");
        }
        boost::asio::post(io_, [owner, h, p] { h(p); });
    });
}
void BoundedDisk::async_move_storage(
    lt::storage_index_t, std::string p, lt::move_flags_t,
    std::function<void(lt::status_t, std::string const &, lt::storage_error const &)> h)
{
    boost::asio::post(io_, [h, p] { h(lt::disk_status::fatal_disk_error, p, unsupported()); });
}
void BoundedDisk::async_rename_file(
    lt::storage_index_t, lt::file_index_t i, std::string name,
    std::function<void(std::string const &, lt::file_index_t, lt::storage_error const &)> h)
{
    boost::asio::post(io_, [h, i, name] { h(name, i, unsupported()); });
}
void BoundedDisk::async_delete_files(lt::storage_index_t, lt::remove_flags_t,
                                     std::function<void(lt::storage_error const &)> h)
{
    boost::asio::post(io_, [h] { h(unsupported()); });
}
void BoundedDisk::async_set_file_priority(
    lt::storage_index_t s, lt::aux::vector<lt::download_priority_t, lt::file_index_t> p,
    std::function<void(lt::storage_error const &, lt::aux::vector<lt::download_priority_t, lt::file_index_t>)> h)
{
    auto owner = lifetime(s).owner.lock();
    boost::asio::post(io_, [owner, h, p = std::move(p)]() mutable { h({}, std::move(p)); });
}
} // namespace nt
