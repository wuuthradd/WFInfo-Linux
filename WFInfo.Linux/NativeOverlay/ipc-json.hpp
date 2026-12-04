#ifndef WFINFO_IPC_JSON_HPP
#define WFINFO_IPC_JSON_HPP

#include <cstring>
#include <cstddef>

/* The wire protocol uses flat JSON objects with scalar values. Scan keys at
 * object level, never inside string values. No allocation or recursion. */
inline const char *ipc_json_space(const char *p)
{
    while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n') ++p;
    return p;
}

inline const char *ipc_json_string_end(const char *p)
{
    if (*p != '"') return nullptr;
    for (++p; *p; ++p) {
        if (static_cast<unsigned char>(*p) < 32) return nullptr;
        if (*p == '"') return p + 1;
        if (*p == '\\') {
            ++p;
            if (!*p || static_cast<unsigned char>(*p) < 32) return nullptr;
        }
    }
    return nullptr;
}

inline const char *ipc_json_find(const char *json, const char *key)
{
    const char *p = ipc_json_space(json);
    if (*p != '{') return nullptr;
    p = ipc_json_space(p + 1);
    const char *found = nullptr;
    const size_t key_len = std::strlen(key);
    if (*p == '}') return nullptr;
    for (;;) {
        const char *end = ipc_json_string_end(p);
        if (!end) return nullptr;
        const bool match = static_cast<size_t>(end - p - 2) == key_len &&
                           std::memcmp(p + 1, key, key_len) == 0;
        p = ipc_json_space(end);
        if (*p != ':') return nullptr;
        p = ipc_json_space(p + 1);
        const char *value = p;
        if (*p == '"') {
            p = ipc_json_string_end(p);
            if (!p) return nullptr;
        } else {
            while (*p && *p != ',' && *p != '}' && ipc_json_space(p) == p) {
                if (*p == '{' || *p == '[' || *p == ']' || *p == ':' || *p == '"')
                    return nullptr;
                ++p;
            }
            if (p == value) return nullptr;
        }
        if (match) {
            if (found) return nullptr;
            found = value;
        }
        p = ipc_json_space(p);
        if (*p == '}') return *ipc_json_space(p + 1) == '\0' ? found : nullptr;
        if (*p != ',') return nullptr;
        p = ipc_json_space(p + 1);
    }
}

inline bool ipc_json_command(const char *value, const char *command)
{
    if (!value || *value != '"') return false;
    const char *end = ipc_json_string_end(value);
    const size_t len = std::strlen(command);
    return end && static_cast<size_t>(end - value - 2) == len &&
           std::memcmp(value + 1, command, len) == 0;
}

#endif
