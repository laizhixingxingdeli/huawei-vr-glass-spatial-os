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
std::wstring g_log_file_path;
int g_log_ref_count = 0;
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

std::wstring Utf8ToWideSmart(const std::string& s) {
    if (s.empty()) return {};
    int need = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s.c_str(), -1, nullptr, 0);
    UINT cp = CP_UTF8;
    if (need <= 0) {
        cp = CP_ACP;
        need = MultiByteToWideChar(CP_ACP, 0, s.c_str(), -1, nullptr, 0);
    }
    if (need <= 1) return {};
    std::wstring w(static_cast<size_t>(need - 1), L'\0');
    MultiByteToWideChar(cp, 0, s.c_str(), -1, w.data(), need);
    return w;
}

std::string WideToUtf8(const std::wstring& w) {
    if (w.empty()) return {};
    int need = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    if (need <= 0) return {};
    std::string out(static_cast<size_t>(need), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()), out.data(), need, nullptr, nullptr);
    return out;
}

std::string Logger::GetModuleDirectory() {
    HMODULE hm = nullptr;
    GetModuleHandleExW(
        GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<LPCWSTR>(&Logger::GetModuleDirectory),
        &hm);
    wchar_t path[2048]{};
    DWORD len = GetModuleFileNameW(hm, path, static_cast<DWORD>(sizeof(path) / sizeof(path[0])));
    if (len == 0 || len >= (sizeof(path) / sizeof(path[0]))) {
        return ".";
    }
    std::wstring full_w(path, len);
    std::string full = WideToUtf8(full_w);
    size_t pos = full.find_last_of("\\/");
    return (pos == std::string::npos) ? "." : full.substr(0, pos);
}

std::string Logger::GetEnvString(const char* name) {
    if (!name || !*name) return {};
    std::wstring wname = Utf8ToWideSmart(name);
    if (wname.empty()) return {};
    DWORD needed = GetEnvironmentVariableW(wname.c_str(), nullptr, 0);
    if (needed <= 1) {
        return {};
    }
    std::wstring wbuf(static_cast<size_t>(needed - 1), L'\0');
    DWORD written = GetEnvironmentVariableW(wname.c_str(), wbuf.data(), needed);
    if (written == 0 || written >= needed) {
        return {};
    }
    wbuf.resize(written);
    return WideToUtf8(wbuf);
}

void Logger::Init(const std::string& log_file_path, bool also_stderr) {
    std::lock_guard<std::mutex> lock(g_log_mutex);
    ++g_log_ref_count;
    g_also_stderr = g_also_stderr || also_stderr;
    std::wstring wpath = Utf8ToWideSmart(log_file_path);
    if (!wpath.empty() && (!g_log_file || wpath != g_log_file_path)) {
        if (g_log_file) {
            fflush(g_log_file);
            fclose(g_log_file);
            g_log_file = nullptr;
        }
        g_log_file = _wfsopen(wpath.c_str(), L"a", _SH_DENYNO);
        g_log_file_path = g_log_file ? wpath : std::wstring{};
    }
}

void Logger::Shutdown() {
    std::lock_guard<std::mutex> lock(g_log_mutex);
    if (g_log_ref_count > 0) {
        --g_log_ref_count;
    }
    if (g_log_ref_count == 0) {
        if (g_log_file) {
            fflush(g_log_file);
            fclose(g_log_file);
            g_log_file = nullptr;
        }
        g_log_file_path.clear();
        g_also_stderr = false;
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
