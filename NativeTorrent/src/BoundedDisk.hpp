#pragma once
#include "BoundedStore.hpp"
#include "ReadTrace.hpp"
#include <boost/asio/executor_work_guard.hpp>
#include <deque>
#include <libtorrent/disk_interface.hpp>
#include <libtorrent/disk_observer.hpp>
#include <libtorrent/io_context.hpp>
#include <libtorrent/socket.hpp>
#include <thread>

namespace nt
{
class BoundedDisk final : public lt::disk_interface, public lt::buffer_allocator_interface
{
  public:
    BoundedDisk(lt::io_context &, std::shared_ptr<BoundedStore>, std::shared_ptr<ReadTrace> = {});
    ~BoundedDisk() override;
    lt::storage_holder new_torrent(lt::storage_params const &, std::shared_ptr<void> const &) override;
    void remove_torrent(lt::storage_index_t) override;
    void async_read(lt::storage_index_t, lt::peer_request const &,
                    std::function<void(lt::disk_buffer_holder, lt::storage_error const &)>,
                    lt::disk_job_flags_t) override;
    bool async_write(lt::storage_index_t, lt::peer_request const &, char const *, std::shared_ptr<lt::disk_observer>,
                     std::function<void(lt::storage_error const &)>, lt::disk_job_flags_t) override;
    void async_hash(lt::storage_index_t, lt::piece_index_t, lt::span<lt::sha256_hash>, lt::disk_job_flags_t,
                    std::function<void(lt::piece_index_t, lt::sha1_hash const &, lt::storage_error const &)>) override;
    void async_hash2(
        lt::storage_index_t, lt::piece_index_t, int, lt::disk_job_flags_t,
        std::function<void(lt::piece_index_t, lt::sha256_hash const &, lt::storage_error const &)>) override;
    void async_move_storage(lt::storage_index_t, std::string, lt::move_flags_t,
                            std::function<void(lt::status_t, std::string const &, lt::storage_error const &)>) override;
    void async_release_files(lt::storage_index_t, std::function<void()>) override;
    void async_check_files(lt::storage_index_t, lt::add_torrent_params const *,
                           lt::aux::vector<std::string, lt::file_index_t>,
                           std::function<void(lt::status_t, lt::storage_error const &)>) override;
    void async_stop_torrent(lt::storage_index_t, std::function<void()>) override;
    void async_rename_file(
        lt::storage_index_t, lt::file_index_t, std::string,
        std::function<void(std::string const &, lt::file_index_t, lt::storage_error const &)>) override;
    void async_delete_files(lt::storage_index_t, lt::remove_flags_t,
                            std::function<void(lt::storage_error const &)>) override;
    void async_set_file_priority(
        lt::storage_index_t, lt::aux::vector<lt::download_priority_t, lt::file_index_t>,
        std::function<void(lt::storage_error const &, lt::aux::vector<lt::download_priority_t, lt::file_index_t>)>)
        override;
    void async_clear_piece(lt::storage_index_t, lt::piece_index_t, std::function<void(lt::piece_index_t)>) override;
    void update_stats_counters(lt::counters &) const override
    {
    }
    std::vector<lt::open_file_state> get_status(lt::storage_index_t) const override
    {
        return {};
    }
    void abort(bool wait) override;
    void submit_jobs() override
    {
        wake_.notify_one();
    }
    void settings_updated() override
    {
    }
    void free_disk_buffer(char *p) override
    {
        delete[] p;
    }
    void free_multiple_buffers(lt::span<char *> p) override
    {
        for (auto *q : p)
            delete[] q;
    }
#if TORRENT_DEBUG_BUFFER_POOL
    void rename_buffer(char *, char const *) override
    {
    }
#endif
  private:
    struct Lifetime
    {
        std::uint64_t epoch;
        std::weak_ptr<void> owner;
    };
    struct Job
    {
        std::function<void()> run;
        std::size_t bytes;
    };
    Lifetime lifetime(lt::storage_index_t) const;
    void enqueue(std::function<void()> work, std::size_t bytes = 0);
    void loop();
    lt::io_context &io_;
    std::shared_ptr<BoundedStore> store_;
    std::shared_ptr<ReadTrace> trace_;
    std::map<lt::storage_index_t, Lifetime> lives_;
    std::uint32_t next_ = 0;
    boost::asio::executor_work_guard<lt::io_context::executor_type> work_;
    std::mutex mutex_;
    std::condition_variable wake_;
    std::deque<Job> queue_;
    std::vector<std::weak_ptr<lt::disk_observer>> observers_;
    std::size_t queued_bytes_ = 0;
    bool stop_ = false, abort_requested_ = false;
    std::thread worker_;
};
} // namespace nt
