// Diagnostic desktop reference. Never linked into the app or production DLL.
#include <libtorrent/alert_types.hpp>
#include <libtorrent/hex.hpp>
#include <libtorrent/ip_filter.hpp>
#include <libtorrent/load_torrent.hpp>
#include <libtorrent/magnet_uri.hpp>
#include <libtorrent/peer_info.hpp>
#include <libtorrent/session.hpp>
#include <libtorrent/session_params.hpp>
#include <libtorrent/settings_pack.hpp>
#include <libtorrent/torrent_info.hpp>
#include <libtorrent/torrent_status.hpp>
#include <nlohmann/json.hpp>
#include <chrono>
#include <fstream>
#include <filesystem>
#include <iostream>
#include <thread>

namespace lt = libtorrent;
using Json = nlohmann::json;
using Clock = std::chrono::steady_clock;

int main(int argc, char **argv)
{
    if (argc < 3) return 2;
    Json config;
    std::ifstream(argv[1]) >> config;
    int timeout = std::clamp(std::atoi(argv[2]), 1, 180);
    int refresh_after = argc > 3 ? std::atoi(argv[3]) : -1;
    int payload_target = argc > 4 ? std::clamp(std::atoi(argv[4]), 0, 1024 * 1024) : 0;
    auto start = Clock::now();
    auto log = [&](Json value) {
        value["elapsedMs"] = std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - start).count();
        std::cout << value.dump() << std::endl;
    };
    bool resolved = false;
    bool payload_completed = false;
    try
    {
        lt::settings_pack settings;
        settings.set_str(lt::settings_pack::listen_interfaces, "0.0.0.0:0");
        settings.set_str(lt::settings_pack::user_agent, "Stremio.NativeTorrent.Reference/1");
        settings.set_bool(lt::settings_pack::enable_dht, config.value("enableDht", false));
        settings.set_bool(lt::settings_pack::enable_lsd, false);
        settings.set_bool(lt::settings_pack::enable_upnp, false);
        settings.set_bool(lt::settings_pack::enable_natpmp, false);
        settings.set_bool(lt::settings_pack::enable_incoming_tcp, false);
        settings.set_bool(lt::settings_pack::enable_incoming_utp, false);
        settings.set_bool(lt::settings_pack::close_redundant_connections, false);
        settings.set_int(lt::settings_pack::connections_limit, 16);
        settings.set_int(lt::settings_pack::stop_tracker_timeout, 1);
        settings.set_int(lt::settings_pack::max_metadata_size, 4 * 1024 * 1024);
        settings.set_int(lt::settings_pack::alert_mask,
                         lt::alert_category::error | lt::alert_category::status | lt::alert_category::connect |
                             lt::alert_category::tracker | lt::alert_category::dht | lt::alert_category::dht_operation);
        {
            lt::session session(lt::session_params{settings});
            lt::ip_filter filter;
            lt::address_v6::bytes_type last;
            last.fill(255);
            filter.add_rule(lt::address_v6{}, lt::address_v6(last), lt::ip_filter::blocked);
            session.set_ip_filter(filter);
            lt::error_code error;
            auto add = config.value("sourceKind", std::string("magnet")) == "torrent"
                           ? lt::load_torrent_file(config.at("source").get<std::string>())
                           : lt::parse_magnet_uri(config.at("source").get<std::string>(), error);
            if (error) throw std::runtime_error(error.message());
            add.trackers = config.value("trackers", std::vector<std::string>{});
            add.save_path = config.at("cachePath").get<std::string>();
            std::filesystem::create_directories(std::filesystem::u8path(add.save_path));
            add.flags &= ~lt::torrent_flags::paused;
            add.flags &= ~lt::torrent_flags::auto_managed;
            add.flags |= lt::torrent_flags::upload_mode;
            if (add.ti) add.piece_priorities.assign(add.ti->num_pieces(), lt::dont_download);
            auto handle = session.add_torrent(add, error);
            if (error) throw std::runtime_error(error.message());
            handle.force_reannounce();
            if (config.value("enableDht", false)) handle.force_dht_announce();
            log({{"event", "reference_started"}, {"enableDht", config.value("enableDht", false)},
                 {"trackers", add.trackers}, {"refreshAfterSeconds", refresh_after},
                 {"defaultTlsVerification", true}, {"payloadMaximumBytes", payload_target}});
            auto next = Clock::now();
            bool refreshed = false;
            bool scheduled = false;
            int scheduled_pieces = 0;
            while (Clock::now() - start < std::chrono::seconds(timeout))
            {
                std::vector<lt::alert *> alerts;
                session.pop_alerts(&alerts);
                for (auto *alert : alerts)
                {
                    Json event = {{"event", "alert"}, {"type", alert->what()}, {"message", alert->message()}};
                    if (auto *stats = lt::alert_cast<lt::dht_stats_alert>(alert))
                    {
                        int nodes = 0;
                        for (auto const &bucket : stats->routing_table) nodes += bucket.num_nodes;
                        event["routingNodes"] = nodes;
                        event["activeLookups"] = Json::array();
                        for (auto const &lookup : stats->active_requests)
                            event["activeLookups"].push_back({{"type", lookup.type}, {"responses", lookup.responses},
                                                              {"outstanding", lookup.outstanding_requests}});
                    }
                    if (auto *failed = lt::alert_cast<lt::tracker_error_alert>(alert))
                    {
                        event["errorCategory"] = failed->error.category().name();
                        event["errorCode"] = failed->error.value();
                        event["errorMessage"] = failed->error.message();
                    }
                    if (auto *peer = lt::alert_cast<lt::peer_connect_alert>(alert))
                        event["socketType"] = static_cast<int>(peer->socket_type);
                    if (auto *reply = lt::alert_cast<lt::dht_reply_alert>(alert)) event["peers"] = reply->num_peers;
                    if (auto *reply = lt::alert_cast<lt::tracker_reply_alert>(alert)) event["peers"] = reply->num_peers;
                    log(std::move(event));
                }
                if (Clock::now() >= next)
                {
                    auto status = handle.status();
                    std::vector<lt::peer_info> peers;
                    handle.get_peer_info(peers);
                    Json sources = Json::array();
                    for (auto const &peer : peers) sources.push_back(static_cast<std::uint8_t>(peer.source));
                    log({{"event", "status"}, {"connectedPeers", status.num_peers}, {"knownPeers", status.list_peers},
                         {"downloadedPayloadBytes", status.total_payload_download}, {"peerSourceFlags", sources},
                         {"hasMetadata", status.has_metadata}});
                    session.post_dht_stats();
                    next = Clock::now() + std::chrono::seconds(5);
                }
                if (refresh_after >= 0 && !refreshed && Clock::now() - start >= std::chrono::seconds(refresh_after))
                {
                    refreshed = true;
                    handle.force_reannounce();
                    if (config.value("enableDht", false)) handle.force_dht_announce();
                    log({{"event", "explicit_delayed_refresh"}});
                }
                if (auto info = handle.torrent_file())
                {
                    if (!resolved)
                    {
                        auto hashes = info->info_hashes();
                        log({{"event", "metadata_resolved"}, {"name", info->name()},
                             {"infoHashV1", lt::aux::to_hex(hashes.v1.to_string())}, {"totalSize", info->total_size()}});
                    }
                    resolved = true;
                    if (payload_target == 0) break;
                    if (!scheduled)
                    {
                        scheduled = true;
                        scheduled_pieces = payload_target / info->piece_length();
                        if (scheduled_pieces == 0) throw std::runtime_error("Reference cap is smaller than one piece");
                        std::vector<lt::download_priority_t> priorities(info->num_pieces(), lt::dont_download);
                        for (int p = 0; p < scheduled_pieces; ++p) priorities[p] = lt::top_priority;
                        handle.prioritize_pieces(priorities);
                        handle.unset_flags(lt::torrent_flags::upload_mode);
                        for (int p = 0; p < scheduled_pieces; ++p) handle.set_piece_deadline(lt::piece_index_t(p), 0);
                        log({{"event", "payload_scheduled"}, {"pieces", scheduled_pieces},
                             {"bytes", scheduled_pieces * info->piece_length()}});
                    }
                    bool complete = true;
                    for (int p = 0; p < scheduled_pieces; ++p)
                        if (!handle.have_piece(lt::piece_index_t(p))) complete = false;
                    if (complete)
                    {
                        payload_completed = true;
                        log({{"event", "payload_verified"}, {"bytes", scheduled_pieces * info->piece_length()}});
                        break;
                    }
                }
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
            }
            log({{"event", "shutdown_begin"}});
        }
        log({{"event", "shutdown_complete"}, {"metadataResolved", resolved}, {"payloadVerified", payload_completed}});
        return resolved && (payload_target == 0 || payload_completed) ? 0 : 3;
    }
    catch (std::exception const &error)
    {
        log({{"event", "fatal"}, {"message", error.what()}});
        return 1;
    }
}
