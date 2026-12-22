// Immediate, read-only MSI action. Ask Restart Manager about actual files, so
// custom acclient.exe names and games in other sessions are covered as well.
#define UNICODE
#include <windows.h>
#include <msiquery.h>
#include <restartmanager.h>
#include <string>

#pragma comment(lib, "Msi.lib")
#pragma comment(lib, "Rstrtmgr.lib")
#pragma comment(linker, "/export:CheckClients=_CheckClients@4")

#ifdef TEST_FIXTURE
#pragma comment(linker, "/export:FailUpgradeTest=_FailUpgradeTest@4")
extern "C" UINT __stdcall FailUpgradeTest(MSIHANDLE install)
{
    PMSIHANDLE message = MsiCreateRecord(0);
    MsiRecordSetString(message, 0, L"Intentional rollback test");
    MsiProcessMessage(install, INSTALLMESSAGE_ERROR, message);
    return ERROR_INSTALL_FAILURE;
}
#endif

static UINT Error(MSIHANDLE install, const wchar_t* text)
{
    PMSIHANDLE message = MsiCreateRecord(0);
    MsiRecordSetString(message, 0, text);
    MsiProcessMessage(install, INSTALLMESSAGE_ERROR, message);
    return ERROR_INSTALL_FAILURE;
}

extern "C" UINT __stdcall CheckClients(MSIHANDLE install)
{
    wchar_t folder[32768];
    DWORD length = ARRAYSIZE(folder);
    const auto failure = L"Setup could not check for running clients. Close the launcher and game clients and retry.";
    if (MsiGetTargetPath(install, L"INSTALLFOLDER", folder, &length) != ERROR_SUCCESS || !length)
        return Error(install, failure);

    std::wstring filter = std::wstring(folder) + L"ThwargFilter.dll";
    std::wstring launcher = std::wstring(folder) + L"ThwargLauncher.exe";
    LPCWSTR files[] = {filter.c_str(), launcher.c_str()};
    DWORD session;
    WCHAR key[CCH_RM_SESSION_KEY + 1] = {};
    if (RmStartSession(&session, 0, key) != ERROR_SUCCESS) return Error(install, failure);
    DWORD status = RmRegisterResources(session, ARRAYSIZE(files), files, 0, nullptr, 0, nullptr);
    UINT needed = 0;
    DWORD reboot = 0;
    if (status == ERROR_SUCCESS)
    {
        // The new launcher hands off in Application.Exit. Allow its last
        // assemblies to unload, but never terminate a game or close another app.
        for (int attempt = 0; attempt < 12; ++attempt)
        {
            UINT count = 0;
            status = RmGetList(session, &needed, &count, nullptr, &reboot);
            if (status != ERROR_MORE_DATA) break;
            Sleep(250);
        }
    }
    RmEndSession(session);
    if (status == ERROR_MORE_DATA || needed || reboot)
        return Error(install, L"Close ThwargLauncher and all games using ThwargFilter, then run setup again. No files were replaced.");
    if (status != ERROR_SUCCESS) return Error(install, failure);
    return ERROR_SUCCESS;
}
