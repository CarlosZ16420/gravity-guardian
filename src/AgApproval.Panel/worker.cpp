#include <windows.h>
#include <string>

// This process and its transaction scripts live outside the tree being replaced.
// Keep supervising the child after the panel exits, including a crash mid-swap.
int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR args, int) {
    // When launched from pwsh, the inherited module search path can hide the
    // Windows PowerShell 5.1 utility modules (including Get-FileHash).
    SetEnvironmentVariableW(L"PSModulePath", nullptr);
    wchar_t module[MAX_PATH]{}, system[MAX_PATH]{};
    if (!GetModuleFileNameW(nullptr, module, MAX_PATH) || !GetSystemDirectoryW(system, MAX_PATH)) return 1;
    const std::wstring path(module);
    const auto dir = path.substr(0, path.find_last_of(L'\\'));
    const auto ps = std::wstring(system) + L"\\WindowsPowerShell\\v1.0\\powershell.exe";
    auto execute = [&](const std::wstring& parameters) -> DWORD {
        auto cmd = L"\"" + ps + L"\" -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" +
                   dir + L"\\apply-update.ps1\" " + parameters;
        STARTUPINFOW si{};
        si.cb = sizeof(si);
        PROCESS_INFORMATION pi{};
        if (!CreateProcessW(ps.c_str(), cmd.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW,
                            nullptr, dir.c_str(), &si, &pi)) return GetLastError();
        CloseHandle(pi.hThread);
        DWORD code = 1;
        if (WaitForSingleObject(pi.hProcess, INFINITE) == WAIT_OBJECT_0) GetExitCodeProcess(pi.hProcess, &code);
        CloseHandle(pi.hProcess);
        return code;
    };
    const std::wstring command(args);
    const bool manual = command.empty() || command == L"--recover";
    const DWORD code = manual ? 0 : execute(command);
    const auto data = dir.substr(0, dir.find_last_of(L'\\'));
    if (GetFileAttributesW((data + L"\\update-transaction.json").c_str()) != INVALID_FILE_ATTRIBUTES) {
        const auto app = data.substr(0, data.find_last_of(L'\\')) + L"\\app";
        return static_cast<int>(execute(L"-RecoverPortable -DataDirectory \"" + data +
                                        L"\" -PluginDirectory \"" + app + L"\""));
    }
    if (GetFileAttributesW((data + L"\\installed-update.json").c_str()) != INVALID_FILE_ATTRIBUTES) {
        // The journal binds recovery to this data directory. Never retry a failed update here.
        return static_cast<int>(execute(L"-RecoverInstalled -DataDirectory \"" + data + L"\""));
    }
    return static_cast<int>(code);
}
