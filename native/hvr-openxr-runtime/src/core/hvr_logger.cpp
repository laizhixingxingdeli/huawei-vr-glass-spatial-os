#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include "hvr_logger.h"

#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <mutex>
#include <share.h>

namespace hvr {

namespace {
std::mutex g_log_mutex;
FILE* g_log_file = nullptr;
bool g_also_stderr = false;
int64_t g_qpc_freq = 0;

void EnsureQpcFreq() {
    if (g_qpc_freq == 0) {
        LARGE_INTEGER freq{};
        QueryPerformanceFrequency(&freq);
        g_qpc_freq = freq.QuadPart > 0 ? freq.QuadPart : 10000000LL;
    }
}

const char* LevelToStr(LogLevel lv) {
    switch (lv) {
        case LogLevel::Debug: return "DEBUG";
        case LogLevel::Info:  return "INFO ";
        case LogLevel::Warn:  return "WARN ";
        case LogLevel::Error: return "ERROR";
        default: return "INFO ";
    }
}
} // namespace

int64_t QpcTicksToNs(int64_t qpc_ticks) {
    EnsureQpcFreq();
    int64_t whole_sec = qpc_ticks / g_qpc_freq;
    int64_t rem = qpc_ticks % g_qpc_freq;
    return whole_sec * 1000000000LL + (rem * 1000000000LL) / g_qpc_freq;
}

int64_t NsToQpcTicks(int64_t time_ns) {
    EnsureQpcFreq();
    int64_t whole_sec = time_ns / 1000000000LL;
    int64_t rem = time_ns % 1000000000LL;
    return whole_sec * g_qpc_freq + (rem * g_qpc_freq) / 1000000000LL;
}

int64_t GetMonotonicTimeNs() {
    LARGE_INTEGER now{};
    QueryPerformanceCounter(&now);
    return QpcTicksToNs(now.QuadPart);
}

std::string Logger::GetModuleDirectory() {
    HMODULE hm = nullptr;
    GetModuleHandleExA(
        GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<LPCSTR>(&Logger::GetModuleDirectory),
        &hm);
    char path[MAX_PATH]{};
    DWORD len = GetModuleFileNameA(hm, path, MAX_PATH);
    if (len == 0 || len >= MAX_PATH) {
        return ".";
    }
    std::string full(path, len);
    size_t pos = full.find_last_of("\\/");
    return (pos == std::string::npos) ? "." : full.substr(0, pos);
}

std::string Logger::GetEnvString(const char* name) {
    if (!name) return {};
    char buf[1024]{};
    DWORD n = GetEnvironmentVariableA(name, buf, sizeof(buf));
    if (n == 0 || n >= sizeof(buf)) {
        return {};
    }
    return std::string(buf, n);
}

void Logger::Init(const std::string& log_file_path, bool also_stderr) {
    std::lock_guard<std::mutex> lock(g_log_mutex);
    g_also_stderr = also_stderr;
    if (g_log_file) {
        fclose(g_log_file);
        g_log_file = nullptr;
    }
    if (!log_file_path.empty()) {
        g_log_file = _fsopen(log_file_path.c_str(), "a", _SH_DENYNO);
    }
}

void Logger::Shutdown() {
    std::lock_guard<std::mutex> lock(g_log_mutex);
    if (g_log_file) {
        fflush(g_log_file);
        fclose(g_log_file);
        g_log_file = nullptr;
    }
}

void Logger::Logf(LogLevel level, const char* tag, const char* fmt, ...) {
    std::lock_guard<std::mutex> lock(g_log_mutex);

    SYSTEMTIME st{};
    GetLocalTime(&st);

    char msg[2048];
    va_list args;
    va_start(args, fmt);
    vsnprintf(msg, sizeof(msg), fmt, args);
    va_end(args);

    char line[2300];
    snprintf(
        line, sizeof(line),
        "[%02u:%02u:%02u.%03u] [%s] [%s] %s\n",
        st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
        LevelToStr(level), tag ? tag : "HVR", msg);

    if (g_log_file) {
        fputs(line, g_log_file);
        fflush(g_log_file);
    }
    if (g_also_stderr) {
        fputs(line, stderr);
    }
    OutputDebugStringA(line);
}

} // namespace hvr
