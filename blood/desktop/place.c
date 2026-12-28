// Where the program is, to find the files that come with it.
#include <stddef.h>
#include <stdint.h>

#if defined(__APPLE__)
#include <mach-o/dyld.h>
#elif defined(_WIN32)
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#else
#include <unistd.h>
#endif

/// Write the path of the program, as UTF-8. Answers its length, or 0 when it is not known or does not fit.
size_t adm_own_path(uint8_t *into, size_t size) {
#if defined(__APPLE__)
    uint32_t room = (uint32_t)size;
    if (_NSGetExecutablePath((char *)into, &room)) return 0;
    size_t length = 0;
    while (length < size && into[length]) length++;
    return length;
#elif defined(_WIN32)
    wchar_t wide[4096];
    DWORD count = GetModuleFileNameW(NULL, wide, 4096);
    if (!count || count == 4096) return 0;
    int length = WideCharToMultiByte(CP_UTF8, 0, wide, (int)count, (char *)into, (int)size, NULL, NULL);
    return length > 0 ? (size_t)length : 0;
#else
    ssize_t length = readlink("/proc/self/exe", (char *)into, size);
    return length > 0 && (size_t)length < size ? (size_t)length : 0;
#endif
}
