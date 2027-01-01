#pragma once

#include <cstdint>
#include <string>

namespace hvr {

enum class LogLevel : int {
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3
};

class Logger {
public:
    static void Init(const std::string& log_file_path, bool also_stderr = false);
    static void Shutdown();
    static void Logf(LogLevel level, const char* tag, const char* fmt, ...);
    static std::string GetModuleDirectory();
    static std::string GetEnvString(const char* name);
};

// UTF-8 <-> UTF-16 wide path/env helpers for Unicode-safe Win32 file & env operations
std::wstring Utf8ToWideSmart(const std::string& s);
std::string WideToUtf8(const std::wstring& w);

// Monotonic high-resolution QPC clock in nanoseconds (compatible with XR_KHR_win32_convert_performance_counter_time)
int64_t GetMonotonicTimeNs();
int64_t QpcTicksToNs(int64_t qpc_ticks);
int64_t NsToQpcTicks(int64_t time_ns);

} // namespace hvr

#define HVR_LOG_DEBUG(tag, ...) ::hvr::Logger::Logf(::hvr::LogLevel::Debug, tag, __VA_ARGS__)
#define HVR_LOG_INFO(tag, ...)  ::hvr::Logger::Logf(::hvr::LogLevel::Info,  tag, __VA_ARGS__)
#define HVR_LOG_WARN(tag, ...)  ::hvr::Logger::Logf(::hvr::LogLevel::Warn,  tag, __VA_ARGS__)
#define HVR_LOG_ERROR(tag, ...) ::hvr::Logger::Logf(::hvr::LogLevel::Error, tag, __VA_ARGS__)
