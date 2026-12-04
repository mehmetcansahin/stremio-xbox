// Owned loopback-only BEP52 fixture seed. No application or user files are used.
#include <libtorrent/session.hpp>
#include <libtorrent/settings_pack.hpp>
#include <libtorrent/create_torrent.hpp>
#include <libtorrent/load_torrent.hpp>
#include <libtorrent/torrent_info.hpp>
#include <libtorrent/torrent_status.hpp>
#include <libtorrent/alert_types.hpp>
#include <libtorrent/hex.hpp>
#include <nlohmann/json.hpp>
#include <chrono>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <thread>

namespace lt = libtorrent;
using Json = nlohmann::json;

int main(int argc, char** argv)
{
    try
    {
        if (argc != 4) throw std::runtime_error("Usage: V2FixtureSeed <new-output-directory> <18891> <max-seconds>");
        auto root = std::filesystem::absolute(std::filesystem::u8path(argv[1]));
        int port = std::stoi(argv[2]), max_seconds = std::stoi(argv[3]);
        if (port != 18891 || max_seconds < 10 || max_seconds > 300) throw std::runtime_error("Invalid bounded seed settings");
        auto payload = root / "payload";
        if (std::filesystem::exists(payload)) throw std::runtime_error("Refusing to overwrite an existing payload directory");
        std::filesystem::create_directories(payload / "fixture");
        constexpr int piece_length = 256 * 1024;
        constexpr std::int64_t video_length = 8 * 1024 * 1024 + 12345;
        {
            std::ofstream file(payload / "fixture/video.bin", std::ios::binary);
            if (!file) throw std::runtime_error("Cannot create owned fixture");
            for (std::int64_t offset = 0; offset < video_length; ++offset)
                file.put(static_cast<char>((offset * 37 + offset / 17 + (offset / piece_length) * 53 + 11) & 255));
            if (!file) throw std::runtime_error("Owned fixture write failed");
        }
        std::string subtitle = "1\n00:00:00,000 --> 00:00:01,000\nOwned BEP52 fixture.\n";
        {
            std::ofstream file(payload / "fixture/z-subtitle.srt", std::ios::binary);
            file.write(subtitle.data(), static_cast<std::streamsize>(subtitle.size()));
        }

        lt::settings_pack settings;
        settings.set_str(lt::settings_pack::listen_interfaces, "127.0.0.1:" + std::to_string(port));
        settings.set_bool(lt::settings_pack::enable_dht, false);
        settings.set_bool(lt::settings_pack::enable_lsd, false);
        settings.set_bool(lt::settings_pack::enable_upnp, false);
        settings.set_bool(lt::settings_pack::enable_natpmp, false);
        settings.set_bool(lt::settings_pack::close_redundant_connections, false);
        settings.set_bool(lt::settings_pack::enable_incoming_utp, false);
        settings.set_bool(lt::settings_pack::enable_outgoing_utp, false);
        settings.set_int(lt::settings_pack::connections_limit, 12);
        settings.set_int(lt::settings_pack::stop_tracker_timeout, 1);
        settings.set_int(lt::settings_pack::alert_mask, lt::alert_category::error | lt::alert_category::status);
        lt::session session(settings);
        std::vector<lt::torrent_handle> handles;
        Json manifest = {{"port", port}, {"host", "127.0.0.1"}, {"pieceLength", piece_length},
            {"videoLength", video_length}, {"videoPath", (payload / "fixture/video.bin").u8string()},
            {"subtitlePath", (payload / "fixture/z-subtitle.srt").u8string()}, {"fixtures", Json::array()}};
        for (bool pure : {true, false})
        {
            lt::file_storage files;
            files.add_file("fixture/video.bin", video_length);
            files.add_file("fixture/z-subtitle.srt", subtitle.size());
            lt::create_torrent creator(files, piece_length, pure ? lt::create_torrent::v2_only : lt::create_flags_t{});
            lt::error_code ec;
            lt::set_piece_hashes(creator, payload.u8string(), ec);
            if (ec) throw std::runtime_error(ec.message());
            auto bytes = creator.generate_buf();
            auto name = pure ? "pure-v2" : "hybrid";
            auto path = root / (std::string(name) + ".torrent");
            {
                std::ofstream torrent(path, std::ios::binary);
                torrent.write(bytes.data(), static_cast<std::streamsize>(bytes.size()));
            }
            auto params = lt::load_torrent_file(path.u8string());
            auto hashes = params.ti->info_hashes();
            Json item = {{"name", name}, {"torrent", path.u8string()},
                         {"infoHashV2", lt::aux::to_hex(hashes.v2.to_string())}};
            if (hashes.has_v1()) item["infoHashV1"] = lt::aux::to_hex(hashes.v1.to_string());
            manifest["fixtures"].push_back(item);
            params.save_path = payload.u8string();
            params.flags &= ~lt::torrent_flags::paused;
            params.flags &= ~lt::torrent_flags::auto_managed;
            handles.push_back(session.add_torrent(params, ec));
            if (ec) throw std::runtime_error(ec.message());
        }
        auto started = std::chrono::steady_clock::now();
        bool ready = false;
        while (std::chrono::steady_clock::now() - started < std::chrono::seconds(max_seconds) &&
               !std::filesystem::exists(root / "STOP"))
        {
            std::vector<lt::alert*> alerts;
            session.pop_alerts(&alerts);
            for (auto* alert : alerts)
            {
                if (lt::alert_cast<lt::listen_failed_alert>(alert) || lt::alert_cast<lt::file_error_alert>(alert) ||
                    lt::alert_cast<lt::torrent_error_alert>(alert)) throw std::runtime_error(alert->message());
            }
            if (!ready)
            {
                bool complete = session.is_listening();
                for (auto const& handle : handles) complete = complete && handle.status().is_seeding;
                if (complete)
                {
                    std::ofstream output(root / "ready.json");
                    output << manifest.dump(2);
                    output.close();
                    std::cout << "READY " << manifest.dump() << std::endl;
                    ready = true;
                }
                else if (std::chrono::steady_clock::now() - started > std::chrono::seconds(20))
                    throw std::runtime_error("Owned fixture failed seed hash-check before deadline");
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(25));
        }
        std::cout << "STOPPED" << std::endl;
        return ready ? 0 : 1;
    }
    catch (std::exception const& error)
    {
        std::cerr << "FAIL " << error.what() << std::endl;
        return 1;
    }
}
