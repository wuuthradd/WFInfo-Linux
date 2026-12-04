/*
 * WFInfo DBMON bridge, captures OutputDebugString via DBWIN_BUFFER.
 * Also handles cursor position queries and continuous cursor file output
 * for Wayland reward selection.
 *
 * Pure Win32, no .NET runtime. Compiles to ~15 KB with MinGW vs 13 MB
 * self-contained .NET, uses <1 MB RAM vs ~86 MB.
 *
 * Build:
 *   zig cc -target x86_64-windows-gnu -O2 -o WFInfo.DbMon.exe dbmon.c
 *
 * Protocol:
 *   stderr: "DBMON_READY\n"  when listening begins
 *   stderr: "DBMON_ERROR: ...\n" on fatal error
 *   stdout: one line per OutputDebugString message (flushed immediately)
 *   stdin:  "CURSOR\n" -> stdout: "CURSOR x y\n" (GetCursorPos response)
 *   stdin:  "FOCUS\n"  -> stdout: "FOCUS 1\n" or "FOCUS 0\n" (is Warframe focused?)
 *
 * Cursor file (for native overlay to read directly):
 *   Writes to WFINFO_CURSOR_FILE (Windows path supplied by the parent).
 *   Format: "x y buttons seq\n"
 *     buttons: bitmask (1=LMB, 2=RMB, 4=MMB)
 *   Only writes on change, polls at ~120 Hz.
 */

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <tlhelp32.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>

/* DBWIN_BUFFER layout: DWORD pid @ offset 0, char data[4092] @ offset 4 */
#define BUFFER_SIZE 4096
#define DATA_OFFSET 4
#define DATA_SIZE   (BUFFER_SIZE - DATA_OFFSET)

static HANDLE hStdin;
static HANDLE hStdout;
static HANDLE hStderr;

static int WriteAll(HANDLE h, const char *data, DWORD len)
{
    while (len != 0)
    {
        DWORD written = 0;
        if (!WriteFile(h, data, len, &written, NULL) || written == 0)
            return 0;
        data += written;
        len -= written;
    }
    return 1;
}

static void WriteStr(HANDLE h, const char *s)
{
    WriteAll(h, s, (DWORD)strlen(s));
}

static void Die(const char *msg)
{
    WriteStr(hStderr, "DBMON_ERROR: ");
    WriteStr(hStderr, msg);
    WriteStr(hStderr, "\n");
    ExitProcess(1);
}

/* One request in flight, acknowledged by the single stdout writer. */
static HANDLE hQueryReady;
static HANDLE hQueryDone;
static volatile LONG cursorStop;
static enum { QUERY_CURSOR, QUERY_FOCUS } query;

static int HandleFocusQuery(void)
{
    HWND fg = GetForegroundWindow();
    if (fg == NULL)
        return WriteAll(hStdout, "FOCUS 1\n", 8);

    DWORD fgPid = 0;
    GetWindowThreadProcessId(fg, &fgPid);
    int focused = 0;
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap != INVALID_HANDLE_VALUE)
    {
        PROCESSENTRY32 pe;
        pe.dwSize = sizeof(pe);
        if (Process32First(snap, &pe))
        {
            do
            {
                if (pe.th32ProcessID == fgPid &&
                    lstrcmpiA(pe.szExeFile, "Warframe.x64.exe") == 0)
                {
                    focused = 1;
                    break;
                }
            } while (Process32Next(snap, &pe));
        }
        CloseHandle(snap);
    }
    return WriteAll(hStdout, focused ? "FOCUS 1\n" : "FOCUS 0\n", 8);
}

static int HandleCursorQuery(void)
{
    POINT p;
    if (!GetCursorPos(&p))
        return WriteAll(hStdout, "CURSOR ERROR\n", 13);

    char resp[64];
    int len = snprintf(resp, sizeof(resp), "CURSOR %ld %ld\n",
                       (long)p.x, (long)p.y);
    return len > 0 && len < (int)sizeof(resp) &&
           WriteAll(hStdout, resp, (DWORD)len);
}

/* Write a complete record before publishing it via a same-directory rename. */
static DWORD WINAPI CursorFileThread(LPVOID param)
{
    (void)param;
    WCHAR path[4096], temp[4096];
    DWORD path_len = GetEnvironmentVariableW(L"WFINFO_CURSOR_FILE", path,
                                             (DWORD)(sizeof(path) / sizeof(path[0])));
    if (path_len == 0 || path_len >= sizeof(path) / sizeof(path[0]) - 32)
        return 0;
    int temp_len = swprintf(temp, sizeof(temp) / sizeof(temp[0]),
                            L"%ls.%lu.%lu.tmp", path, (unsigned long)GetCurrentProcessId(),
                            (unsigned long)GetTickCount());
    if (temp_len < 0 || temp_len >= (int)(sizeof(temp) / sizeof(temp[0])))
        return 0;

    LONG prev_x = 0, prev_y = 0;
    int prev_btn = -1;
    unsigned int seq = (unsigned int)GetTickCount();

    while (InterlockedCompareExchange(&cursorStop, 0, 0) == 0)
    {
        POINT p;
        if (GetCursorPos(&p))
        {
            int btn = 0;
            if (GetAsyncKeyState(VK_LBUTTON) & 0x8000) btn |= 1;
            if (GetAsyncKeyState(VK_RBUTTON) & 0x8000) btn |= 2;
            if (GetAsyncKeyState(VK_MBUTTON) & 0x8000) btn |= 4;

            if (p.x != prev_x || p.y != prev_y || btn != prev_btn)
            {
                /* No shared temp filename across DBMON processes. */
                HANDLE hFile = CreateFileW(temp, GENERIC_WRITE, 0, NULL,
                    CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
                if (hFile != INVALID_HANDLE_VALUE)
                {
                    char buf[64];
                    int len = snprintf(buf, sizeof(buf), "%ld %ld %d %u\n",
                                       (long)p.x, (long)p.y, btn, seq + 1u);
                    int ok = len > 0 && len < (int)sizeof(buf) &&
                             WriteAll(hFile, buf, (DWORD)len);
                    if (!CloseHandle(hFile)) ok = 0;
                    if (ok && MoveFileExW(temp, path, MOVEFILE_REPLACE_EXISTING))
                    {
                        ++seq;
                        prev_x = p.x;
                        prev_y = p.y;
                        prev_btn = btn;
                    }
                    else
                        DeleteFileW(temp);
                }
            }
        }
        Sleep(8);  /* ~120 Hz */
    }
    DeleteFileW(temp);
    return 0;
}

/* Byte stream framing: accept complete CURSOR/FOCUS lines only. */
static DWORD WINAPI StdinReaderThread(LPVOID param)
{
    (void)param;
    char buf[64], line[16];
    size_t used = 0;
    int discard = 0;
    DWORD nRead;

    while (ReadFile(hStdin, buf, sizeof(buf), &nRead, NULL) && nRead > 0)
    {
        for (DWORD i = 0; i < nRead; ++i)
        {
            char c = buf[i];
            if (c == '\n')
            {
                if (!discard)
                {
                    if (used && line[used - 1] == '\r') --used;
                    if (used == 6 && memcmp(line, "CURSOR", 6) == 0)
                        query = QUERY_CURSOR;
                    else if (used == 5 && memcmp(line, "FOCUS", 5) == 0)
                        query = QUERY_FOCUS;
                    else
                    {
                        used = 0;
                        continue;
                    }
                    if (!SetEvent(hQueryReady) ||
                        WaitForSingleObject(hQueryDone, INFINITE) != WAIT_OBJECT_0)
                        return 1;
                }
                used = 0;
                discard = 0;
            }
            else if (!discard)
            {
                if (used < sizeof(line)) line[used++] = c;
                else discard = 1;
            }
        }
    }
    return 0;
}

int main(void)
{
    hStdin  = GetStdHandle(STD_INPUT_HANDLE);
    hStdout = GetStdHandle(STD_OUTPUT_HANDLE);
    hStderr = GetStdHandle(STD_ERROR_HANDLE);

    if (!hStdin || hStdin == INVALID_HANDLE_VALUE ||
        !hStdout || hStdout == INVALID_HANDLE_VALUE)
        Die("Invalid standard handles");

    /* INVALID_HANDLE_VALUE = backed by system page file, not a disk file */
    HANDLE hMapping = CreateFileMappingA(
        INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0, BUFFER_SIZE, "DBWIN_BUFFER");
    if (!hMapping)
        Die("CreateFileMapping failed");

    char *pBuffer = (char *)MapViewOfFile(hMapping, FILE_MAP_READ, 0, 0, BUFFER_SIZE);
    if (!pBuffer)
        Die("MapViewOfFile failed");

    /* Auto-reset events for DBWIN producer/consumer handshake */
    HANDLE hBufferReady = CreateEventA(NULL, FALSE, FALSE, "DBWIN_BUFFER_READY");
    if (!hBufferReady)
        Die("CreateEvent DBWIN_BUFFER_READY failed");

    HANDLE hDataReady = CreateEventA(NULL, FALSE, FALSE, "DBWIN_DATA_READY");
    if (!hDataReady)
        Die("CreateEvent DBWIN_DATA_READY failed");

    hQueryReady = CreateEventA(NULL, FALSE, FALSE, NULL);
    hQueryDone = CreateEventA(NULL, FALSE, FALSE, NULL);
    if (!hQueryReady || !hQueryDone)
        Die("CreateEvent query failed");

    HANDLE hReader = CreateThread(NULL, 0, StdinReaderThread, NULL, 0, NULL);
    if (!hReader)
        Die("CreateThread stdin failed");

    HANDLE hWriter = CreateThread(NULL, 0, CursorFileThread, NULL, 0, NULL);
    if (!hWriter)
        Die("CreateThread cursor failed");

    if (!SetEvent(hBufferReady))
        Die("SetEvent DBWIN_BUFFER_READY failed");
    if (!WriteAll(hStderr, "DBMON_READY\n", 12))
        ExitProcess(1);

    /* Prioritize query and EOF over a continuous debug-message stream. */
    HANDLE waitHandles[3] = { hReader, hQueryReady, hDataReady };
    int result = 0;

    for (;;)
    {
        DWORD wait = WaitForMultipleObjects(3, waitHandles, FALSE, INFINITE);

        if (wait == WAIT_OBJECT_0)
        {
            DWORD code = 1;
            if (GetExitCodeThread(hReader, &code)) result = code != 0;
            else result = 1;
            break; /* stdin EOF, parent is gone */
        }
        if (wait == WAIT_OBJECT_0 + 2)
        {
            const char *data = pBuffer + DATA_OFFSET;

            int len = 0;
            while (len < DATA_SIZE && data[len] != '\0')
                len++;

            while (len > 0 && (data[len - 1] == ' '  || data[len - 1] == '\t' ||
                               data[len - 1] == '\r' || data[len - 1] == '\n'))
                len--;

            int start = 0;
            while (start < len && (data[start] == ' '  || data[start] == '\t' ||
                                   data[start] == '\r' || data[start] == '\n'))
                start++;

            /* Copy before releasing the producer; stdout may block. */
            char message[DATA_SIZE + 1];
            int count = len - start;
            if (count > 0)
            {
                memcpy(message, data + start, (size_t)count);
                message[count++] = '\n';
            }
            if (!SetEvent(hBufferReady))
                Die("SetEvent DBWIN_BUFFER_READY failed");
            if (count > 0 && !WriteAll(hStdout, message, (DWORD)count))
                break;
        }
        else if (wait == WAIT_OBJECT_0 + 1)
        {
            int ok = query == QUERY_CURSOR ? HandleCursorQuery() : HandleFocusQuery();
            if (!ok) break;
            if (!SetEvent(hQueryDone))
                Die("SetEvent query failed");
        }
        else
        {
            result = 1;
            break;
        }
    }

    InterlockedExchange(&cursorStop, 1);
    WaitForSingleObject(hWriter, 500);
    CloseHandle(hWriter);
    /* ExitProcess releases any remaining thread handles. */
    UnmapViewOfFile(pBuffer);
    CloseHandle(hMapping);
    CloseHandle(hBufferReady);
    CloseHandle(hDataReady);
    ExitProcess((UINT)result);
    return result;
}
