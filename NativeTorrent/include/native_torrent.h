#pragma once
#include <stdint.h>
#if defined(_WIN32)
#define NT_API extern "C" __declspec(dllexport)
#define NT_CALL __cdecl
#else
#define NT_API extern "C" __attribute__((visibility("default")))
#define NT_CALL
#endif
// All strings are UTF-8. JSON output lengths include the terminal NUL.
// Query with buffer=nullptr, capacity=0. Undersized buffers are not written.
NT_API uint64_t NT_CALL nt_create(char const *config_json);
NT_API int NT_CALL nt_metadata(uint64_t token, void *buffer, int capacity);
NT_API int NT_CALL nt_status(uint64_t token, void *buffer, int capacity);
NT_API int NT_CALL nt_get_torrent_blob(uint64_t token, void *buffer, int capacity);
NT_API int NT_CALL nt_select_file(uint64_t token, int file_index);
NT_API int NT_CALL nt_read_at(uint64_t token, int file_index, int64_t offset, void *buffer, int count, int timeout_ms);
// A nonzero ID is unique per logical read, retained across timeout retries.
// Always end the ID when its caller completes/cancels (including between polls).
// Register synchronously before dispatching work so seek can fence queued reads.
NT_API void NT_CALL nt_begin_read(uint64_t token, uint64_t read_id, int file_index, int64_t offset);
NT_API int NT_CALL nt_read_at_id(uint64_t token, uint64_t read_id, int file_index, int64_t offset,
                                void *buffer, int count, int timeout_ms);
NT_API void NT_CALL nt_end_read(uint64_t token, uint64_t read_id);
// Explicit seek/epoch fence; clearing a scheduling hint alone is not a seek.
NT_API void NT_CALL nt_reset_read_waits(uint64_t token, int file_index);
// update_scheduling publishes a persistent forward hint for the selected file.
// target_bytes=0 with update_scheduling clears it (seek/stop). Other files can
// inspect availability but cannot replace the selected file's forward hint.
NT_API int NT_CALL nt_buffer(uint64_t token, int file_index, int64_t offset, int64_t target_bytes,
                             int update_scheduling, void *buffer, int capacity);
NT_API void NT_CALL nt_cancel(uint64_t token);
NT_API int NT_CALL nt_close(uint64_t token);
NT_API int NT_CALL nt_refresh_peers(uint64_t token);
NT_API int NT_CALL nt_update_peers(uint64_t token, char const *peers_json);
NT_API int NT_CALL nt_version();
