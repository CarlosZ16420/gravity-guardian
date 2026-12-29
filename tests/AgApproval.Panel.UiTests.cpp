// Exercise the real native controls and window procedure without starting services,
// checking the network, changing startup settings, or using the user's data.
#include <windows.h>
#include <shellapi.h>
#include <string>
int testMessageBoxCount = 0;
std::wstring testMessageBoxText;
int TestMessageBoxW(HWND, LPCWSTR text, LPCWSTR, UINT) {
    ++testMessageBoxCount;
    testMessageBoxText = text;
    return IDOK;
}
#define MessageBoxW TestMessageBoxW
NOTIFYICONDATAW testTrayData{};
DWORD testTrayAction = 0;
BOOL TestShellNotifyIconW(DWORD action, PNOTIFYICONDATAW data) {
    testTrayAction = action;
    testTrayData = *data;
    return TRUE;
}
#define Shell_NotifyIconW TestShellNotifyIconW
UINT testLayoutDpi = 0;
UINT TestGetDpiForWindow(HWND hwnd) { return testLayoutDpi ? testLayoutDpi : GetDpiForWindow(hwnd); }
#define GetDpiForWindow TestGetDpiForWindow
// Observe the destination during background painting, not only the finished
// screenshot: an intermediate blank frame is the hover flicker regression.
HDC testDrawTarget = nullptr;
POINT testDrawProbe{};
COLORREF testDrawInitialPixel = CLR_INVALID;
bool testSawIntermediateFrame = false;
int TestFillRect(HDC hdc, const RECT* bounds, HBRUSH brush) {
    const int result = FillRect(hdc, bounds, brush);
    if (testDrawTarget && GetPixel(testDrawTarget, testDrawProbe.x, testDrawProbe.y) != testDrawInitialPixel)
        testSawIntermediateFrame = true;
    return result;
}
#define FillRect TestFillRect
#define wWinMain PanelApplicationEntry
#include "../src/AgApproval.Panel/main.cpp"
#undef wWinMain
#undef FillRect
#undef Shell_NotifyIconW
#undef GetDpiForWindow
#undef MessageBoxW

using namespace panel;

LRESULT CALLBACK UiTestWindowProc(HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam) {
    if (message == WM_CREATE) {
        g_app.hwnd = hwnd;
        ConfigureFramelessWindow(hwnd);
        g_app.brushBg = CreateSolidBrush(kBackground);
        g_app.brushCard = CreateSolidBrush(RGB(255, 255, 255));
        if (!LoadPanelIcons(hwnd)) return -1;
        CreateChildControls(hwnd);
        SyncControlsToUi();
        return 0;
    }
    return WndProc(hwnd, message, wParam, lParam);
}

bool SaveWindowPreview(HWND target, const wchar_t* filename) {
    RECT client{};
    GetClientRect(target, &client);
    BITMAPINFO info{};
    info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biWidth = client.right;
    info.bmiHeader.biHeight = -client.bottom;
    info.bmiHeader.biPlanes = 1;
    info.bmiHeader.biBitCount = 32;
    info.bmiHeader.biCompression = BI_RGB;
    void* pixels = nullptr;
    HBITMAP bitmap = CreateDIBSection(nullptr, &info, DIB_RGB_COLORS, &pixels, nullptr, 0);
    HDC hdc = CreateCompatibleDC(nullptr);
    if (!bitmap || !hdc) return false;
    auto previous = SelectObject(hdc, bitmap);
    SendMessageW(target, WM_PRINT, reinterpret_cast<WPARAM>(hdc), PRF_CLIENT | PRF_CHILDREN | PRF_ERASEBKGND);
    SelectObject(hdc, previous);
    DeleteDC(hdc);
    UINT count = 0, size = 0;
    Gdiplus::GetImageEncodersSize(&count, &size);
    std::vector<BYTE> buffer(size);
    auto* codecs = reinterpret_cast<Gdiplus::ImageCodecInfo*>(buffer.data());
    Gdiplus::GetImageEncoders(count, size, codecs);
    bool saved = false;
    {
        Gdiplus::Bitmap image(bitmap, nullptr);
        for (UINT i = 0; i < count; ++i) {
            if (std::wstring(codecs[i].MimeType) == L"image/png") {
                saved = image.Save(JoinPath(GetDirectoryName(GetExecutablePath()), filename).c_str(), &codecs[i].Clsid) == Gdiplus::Ok;
                break;
            }
        }
    }
    DeleteObject(bitmap);
    return saved;
}

bool SavePopupPreview(const wchar_t* filename) {
    return SaveWindowPreview(g_app.updatePopup, filename);
}

int wmain(int argc, wchar_t** argv) {
    const bool interactive = argc > 1 && std::wstring(argv[1]) == L"--interactive";
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    INITCOMMONCONTROLSEX common{sizeof(common), ICC_STANDARD_CLASSES | ICC_DATE_CLASSES};
    InitCommonControlsEx(&common);
    Gdiplus::GdiplusStartupInput graphicsInput;
    ULONG_PTR graphicsToken = 0;
    if (Gdiplus::GdiplusStartup(&graphicsToken, &graphicsInput, nullptr) != Gdiplus::Ok) return 1;
    g_app.hInst = GetModuleHandleW(nullptr);
    // Simulate a delayed initial snapshot. No worker/network starts before it arrives.
    g_app.cfg.autoCheckUpdates = true;
    g_app.startupUpdatePending = true;
    g_app.state.pluginInstalled = false;
    if (TakeStartupUpdateCheck(WorkKind::RefreshAll)) return 1;
    g_app.state.pluginInstalled = true;
    int startupChecks = 0;
    if (TakeStartupUpdateCheck(WorkKind::InitialRefresh) && g_app.state.pluginInstalled) ++startupChecks;
    if (TakeStartupUpdateCheck(WorkKind::InitialRefresh)) ++startupChecks;
    if (startupChecks != 1) return 1;
    WriteStdoutUtf8("PASS F09 startup update waits for the installed snapshot and is consumed exactly once\n");
    g_app.cfg.autoCheckUpdates = false;
    g_app.state.pluginInstalled = false;
    g_app.cfg.dataDirectory = JoinPath(GetDirectoryName(GetExecutablePath()), L"unused-test-data");
    g_app.cfg.pluginDirectory = JoinPath(g_app.cfg.dataDirectory, L"unused-plugin");
    WNDCLASSEXW windowClass{sizeof(windowClass)};
    windowClass.lpfnWndProc = UiTestWindowProc;
    windowClass.hInstance = g_app.hInst;
    windowClass.lpszClassName = L"GravityGuardianPanelUiTests";
    RegisterClassExW(&windowClass);
    HWND hwnd = CreateWindowExW(kPanelExStyle, windowClass.lpszClassName, L"Panel UI tests",
        kPanelStyle, 0, 0, kPanelWidth, kCompactHeight, nullptr, nullptr, g_app.hInst, nullptr);
    if (!hwnd) return 1;
    int failed = 0;
    auto check = [&](bool ok, const char* label) {
        WriteStdoutUtf8(std::string(ok ? "PASS " : "FAIL ") + label + "\n");
        if (!ok) ++failed;
    };
    const auto fixture = JoinPath(GetDirectoryName(GetExecutablePath()), L"path-recovery");
    const auto gemini = JoinPath(fixture, L"custom-gemini");
    const auto plugin = JoinPath(gemini, L"config\\plugins\\gravity-guardian");
    const auto data = JoinPath(fixture, L"custom-data");
    EnsureDirectoryTree(plugin);
    WriteFileUtf8Atomic(JoinPath(plugin, L"plugin.json"), "{\"name\":\"gravity-guardian\"}");
    JsonValue approval;
    JsonValue::Parse("{}", approval);
    for (const auto& entry : {std::pair{"dataDirectory", data}, std::pair{"antigravityConfigDirectory", JoinPath(gemini, L"config")}}) {
        JsonValue value; value.kind = JsonValue::Kind::String; value.strVal = WideToUtf8(entry.second);
        approval.objVal[entry.first] = value;
    }
    WriteFileUtf8Atomic(JoinPath(plugin, L"approval.json"), approval.Dump());
    PanelConfig recovered;
    recovered.geminiRoot = JoinPath(fixture, L"default");
    recovered.pluginDirectory = JoinPath(recovered.geminiRoot, L"config\\plugins\\gravity-guardian");
    recovered.dataDirectory = L"default-data";
    RestoreInstalledPanelPaths(recovered, JoinPath(plugin, L"app"), false, false, false);
    check(SamePanelPath(recovered.geminiRoot, gemini) && SamePanelPath(recovered.dataDirectory, data) && SamePanelPath(recovered.pluginDirectory, plugin),
          "R02 ordinary and minimized startup recover custom installation paths");
    recovered.dataDirectory = L"explicit-data";
    RestoreInstalledPanelPaths(recovered, JoinPath(plugin, L"app"), true, true, true);
    check(recovered.dataDirectory == L"explicit-data", "R02 explicit data path wins over installed configuration");
    PanelConfig wrong = recovered;
    wrong.geminiRoot = JoinPath(fixture, L"other-root");
    wrong.dataDirectory = L"sentinel";
    RestoreInstalledPanelPaths(wrong, JoinPath(plugin, L"app"), true, false, true);
    check(wrong.dataDirectory == L"sentinel", "R02 mismatched explicit Gemini root cannot adopt another installation");
    g_app.nid.uFlags = NIF_ICON | NIF_TIP;
    SendMessageW(hwnd, TaskbarCreatedMessage(), 0, 0);
    check(testTrayAction == NIM_ADD && testTrayData.hWnd == hwnd && testTrayData.uCallbackMessage == WM_APP_TRAY &&
          testTrayData.uFlags == (NIF_MESSAGE | NIF_ICON | NIF_TIP), "R11 taskbar recreation restores icon and mouse callback");
    auto rect = [&](HWND control) {
        RECT value{};
        GetWindowRect(control, &value);
        MapWindowPoints(HWND_DESKTOP, hwnd, reinterpret_cast<POINT*>(&value), 2);
        return value;
    };
    auto hit = [&](int x, int y) {
        POINT point{Scale(hwnd, x), Scale(hwnd, y)};
        ClientToScreen(hwnd, &point);
        return SendMessageW(hwnd, WM_NCHITTEST, 0, MAKELPARAM(point.x, point.y));
    };
    check((GetWindowLongPtrW(hwnd, GWL_STYLE) & (WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX)) == 0,
          "native caption and caption buttons are absent from the actual window style");
    for (WPARAM active : {FALSE, TRUE, FALSE, TRUE}) SendMessageW(hwnd, WM_NCACTIVATE, active, 0);
    SendMessageW(hwnd, WM_ENTERSIZEMOVE, 0, 0);
    SetWindowPos(hwnd, nullptr, 10, 10, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    SendMessageW(hwnd, WM_EXITSIZEMOVE, 0, 0);
    RECT windowBounds{}, clientBounds{};
    GetWindowRect(hwnd, &windowBounds);
    GetClientRect(hwnd, &clientBounds);
    check((GetWindowLongPtrW(hwnd, GWL_STYLE) & WS_CAPTION) == 0 &&
          windowBounds.right - windowBounds.left == clientBounds.right &&
          windowBounds.bottom - windowBounds.top == clientBounds.bottom && !IsWindowVisible(hwnd),
          "activation and move-frame changes retain a caption-free full client area without showing the window");
    check(hit(17, 18) == HTCAPTION && hit(100, 18) == HTCAPTION && hit(168, 18) == HTCAPTION,
          "brand and empty header support native window dragging");
    check(hit(185, 18) == HTCLIENT && hit(207, 18) == HTCLIENT &&
          hit(229, 18) == HTCLIENT && hit(251, 18) == HTCLIENT,
          "header actions are clickable, outside the drag region");
    wchar_t name[96]{};
    GetWindowTextW(g_app.btnHide, name, static_cast<int>(std::size(name)));
    check(std::wstring(name).find(L"托盘") != std::wstring::npos,
          "icon-only close button exposes its tray behavior to accessibility");

    auto readIconCenterAndCorner = [](HICON icon, uint32_t& cornerPixel, uint32_t& centerPixel) {
        ICONINFO info{};
        if (!icon || !GetIconInfo(icon, &info)) return false;
        BITMAP bm{};
        bool ok = info.hbmColor && GetObjectW(info.hbmColor, sizeof(bm), &bm) && bm.bmWidth > 0 && bm.bmHeight > 0;
        if (ok) {
            BITMAPINFO bmi{};
            bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
            bmi.bmiHeader.biWidth = bm.bmWidth;
            bmi.bmiHeader.biHeight = -bm.bmHeight;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = BI_RGB;
            std::vector<uint32_t> pixels(static_cast<size_t>(bm.bmWidth) * static_cast<size_t>(bm.bmHeight));
            HDC screen = GetDC(nullptr);
            ok = GetDIBits(screen, info.hbmColor, 0, static_cast<UINT>(bm.bmHeight),
                           pixels.data(), &bmi, DIB_RGB_COLORS) == bm.bmHeight;
            ReleaseDC(nullptr, screen);
            if (ok) {
                cornerPixel = pixels[0];
                centerPixel = pixels[static_cast<size_t>(bm.bmHeight / 2) * static_cast<size_t>(bm.bmWidth) +
                                     static_cast<size_t>(bm.bmWidth / 2)];
            }
        }
        if (info.hbmColor) DeleteObject(info.hbmColor);
        if (info.hbmMask) DeleteObject(info.hbmMask);
        return ok;
    };
    auto isOpaqueWhite = [](uint32_t px) {
        return (px >> 24) == 255 && ((px >> 16) & 0xff) >= 245 &&
               ((px >> 8) & 0xff) >= 245 && (px & 0xff) >= 245;
    };
    uint32_t appCorner = 0, appCenter = 0, trayCorner = 0, trayCenter = 0;
    check(readIconCenterAndCorner(g_app.iconAppLarge, appCorner, appCenter) &&
          (appCorner >> 24) == 0 && isOpaqueWhite(appCenter),
          "window/taskbar icon has transparent exterior and pure white squircle center");
    Gdiplus::Color brandCorner, brandCenter;
    check(g_app.brandBitmap && g_app.brandBitmap->GetWidth() == 256 && g_app.brandBitmap->GetHeight() == 256 &&
          g_app.brandBitmap->GetPixel(0, 0, &brandCorner) == Gdiplus::Ok && brandCorner.GetA() == 0 &&
          g_app.brandBitmap->GetPixel(128, 128, &brandCenter) == Gdiplus::Ok && brandCenter.GetA() == 0 &&
          readIconCenterAndCorner(g_app.iconNormal, trayCorner, trayCenter) &&
          (trayCorner >> 24) == 0 && (trayCenter >> 24) == 0,
          "in-app brand bitmap and tray icon preserve transparent background and central star cutout");
    g_app.state.pluginInstalled = true;
    g_app.state.serviceRunning = false;
    g_app.state.takeoverEnabled = true;
    UpdateTrayAppearance();
    check(g_app.nid.hIcon == g_app.iconGray &&
          SendMessageW(hwnd, WM_GETICON, ICON_BIG, 0) == reinterpret_cast<LPARAM>(g_app.iconAppLarge) &&
          SendMessageW(hwnd, WM_GETICON, ICON_SMALL, 0) == reinterpret_cast<LPARAM>(g_app.iconAppSmall),
          "inactive state grays only the tray icon while taskbar and window icons keep the white tile");
    g_app.state.serviceRunning = true;
    UpdateTrayAppearance();
    check(g_app.nid.hIcon == g_app.iconNormal &&
          SendMessageW(hwnd, WM_GETICON, ICON_BIG, 0) == reinterpret_cast<LPARAM>(g_app.iconAppLarge) &&
          SendMessageW(hwnd, WM_GETICON, ICON_SMALL, 0) == reinterpret_cast<LPARAM>(g_app.iconAppSmall),
          "active state restores color tray icon while preserving the white-tile window icons");

    for (bool banner : {false, true}) {
        for (bool preferences : {false, true}) {
            g_app.state.pluginInstalled = true;
            g_app.state.serviceRunning = true;
            g_app.state.serviceDetail = L"审批服务运行中";
            g_app.state.takeoverEnabled = true;
            g_app.state.updateAvailable = banner;
            g_app.preferencesOpen = preferences;
            SyncControlsToUi();
            const auto status = rect(g_app.lblStatus);
            const auto toggle = rect(g_app.btnApprovalTakeover);
            const auto title = rect(g_app.lblStatsTitle);
            const auto date = rect(g_app.btnStatsDate);
            check(status.right <= toggle.left && toggle.right == Scale(hwnd, kPanelWidth - kContentInset) && title.right < date.left,
                  "status switch stays right aligned and date action stays clear of its title");
        }
    }

    ApprovalStats usage;
    usage.total = 128;
    usage.model = 42;
    usage.approved = 39;
    usage.denied = 3;
    usage.delegated = 86;
    usage.inputTokens = 46557750;
    usage.cachedTokens = 4215168;
    usage.outputTokens = 39226;
    usage.costUsd = 1.42;
    g_app.stats.today = usage;
    g_app.stats.logsSizeBytes = 2457600;
    g_app.statsLoaded = true;
    g_app.state.agFound = true;
    g_app.state.agVersion = L"2.34.0";
    g_app.cfg.antigravityPath = GetExecutablePath();
    g_app.state.orcaFound = true;
    g_app.state.orcaVersion = L"1.4.0";
    g_app.cfg.orcaPath = GetExecutablePath();
    g_app.state.guardianAuthStatus = L"credentials_found";
    g_app.state.updateAvailable = false;
    g_app.appsOpen = false;
    g_app.preferencesOpen = false;
    SyncControlsToUi();
    check(!g_app.appsOpen &&
          !(GetWindowLongPtrW(g_app.lblAgTitle, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.btnTakeoverAg, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.btnBrowseAg, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.lblOrcaTitle, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.btnTakeoverOrca, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.btnBrowseOrca, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.btnInstallRepair, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.btnUninstall, GWL_STYLE) & WS_VISIBLE),
          "apps section starts collapsed by default and hides host controls");
    SetWindowTextW(g_app.lblAgPath, L"C:\\Users\\Public\\Antigravity\\Antigravity.exe");
    SetWindowTextW(g_app.lblOrcaPath, L"C:\\Program Files\\Orca\\Orca.exe");
    check(SaveWindowPreview(hwnd, L"panel-compact.png"), "compact panel renders offscreen preview");
    GetClientRect(hwnd, &clientBounds);
    check(clientBounds.right == Scale(hwnd, kPanelWidth) && clientBounds.bottom == Scale(hwnd, kCompactHeight),
          "compact panel keeps the reference proportions at its smaller size");

    g_app.appsOpen = true;
    SyncControlsToUi();
    SetWindowTextW(g_app.lblAgPath, L"C:\\Users\\Public\\Antigravity\\Antigravity.exe");
    SetWindowTextW(g_app.lblOrcaPath, L"C:\\Program Files\\Orca\\Orca.exe");
    check(SaveWindowPreview(hwnd, L"panel-apps-expanded.png"), "expanded apps panel renders offscreen preview");
    {
        const auto agTitle = rect(g_app.lblAgTitle);
        const auto agSwitch = rect(g_app.btnTakeoverAg);
        const auto agPath = rect(g_app.lblAgPath);
        const auto agBrowse = rect(g_app.btnBrowseAg);
        const auto orcaTitle = rect(g_app.lblOrcaTitle);
        const auto orcaSwitch = rect(g_app.btnTakeoverOrca);
        const auto orcaPath = rect(g_app.lblOrcaPath);
        const auto orcaBrowse = rect(g_app.btnBrowseOrca);
        const int agPathMidY = (agPath.top + agPath.bottom) / 2;
        const int agBrowseMidY = (agBrowse.top + agBrowse.bottom) / 2;
        const int orcaPathMidY = (orcaPath.top + orcaPath.bottom) / 2;
        const int orcaBrowseMidY = (orcaBrowse.top + orcaBrowse.bottom) / 2;
        check(agTitle.right <= agSwitch.left && agSwitch.right == Scale(hwnd, kPanelWidth - kContentInset) &&
              agSwitch.bottom <= agBrowse.top && agPath.right <= agBrowse.left && agBrowse.right == Scale(hwnd, kPanelWidth - kContentInset) &&
              std::abs(agPathMidY - agBrowseMidY) <= Scale(hwnd, 2),
              "Antigravity switch stays on title line and browse button aligns with path line");
        check(agBrowse.bottom < orcaTitle.top &&
              orcaTitle.right <= orcaSwitch.left && orcaSwitch.right == Scale(hwnd, kPanelWidth - kContentInset) &&
              orcaSwitch.bottom <= orcaBrowse.top && orcaPath.right <= orcaBrowse.left && orcaBrowse.right == Scale(hwnd, kPanelWidth - kContentInset) &&
              std::abs(orcaPathMidY - orcaBrowseMidY) <= Scale(hwnd, 2),
              "Orca switch stays on title line and browse button aligns with path line");

        // Compatibility checks: both, Orca-only, Antigravity-only, zero MessageBox errors.
        const int msgsBefore = testMessageBoxCount;
        const auto savedAg = g_app.cfg.antigravityPath;
        const auto savedOrca = g_app.cfg.orcaPath;
        g_app.cfg.antigravityPath = L"";
        g_app.state.agFound = false;
        g_app.state.agVersion.clear();
        SyncControlsToUi();
        GetWindowTextW(g_app.btnLaunchAg, name, static_cast<int>(std::size(name)));
        check(IsWindowEnabled(g_app.btnLaunchAg) && std::wstring(name) == L"启动 Orca",
              "Orca-only configuration enables launch for Orca without error");

        g_app.cfg.antigravityPath = savedAg;
        g_app.state.agFound = true;
        g_app.cfg.orcaPath = L"";
        g_app.state.orcaFound = false;
        g_app.state.orcaVersion.clear();
        SyncControlsToUi();
        GetWindowTextW(g_app.btnLaunchAg, name, static_cast<int>(std::size(name)));
        check(IsWindowEnabled(g_app.btnLaunchAg) && std::wstring(name) == L"启动 Antigravity",
              "Antigravity-only configuration enables launch for Antigravity without error");

        g_app.cfg.orcaPath = savedOrca;
        g_app.state.orcaFound = true;
        g_app.state.orcaVersion = L"1.4.0";
        SyncControlsToUi();
        check(testMessageBoxCount == msgsBefore, "host compatibility modes produce zero MessageBox errors");
    }
    LOGFONTW appFont{}, orcaFont{}, authFont{};
    GetObjectW(reinterpret_cast<HFONT>(SendMessageW(g_app.lblAgTitle, WM_GETFONT, 0, 0)), sizeof(appFont), &appFont);
    GetObjectW(reinterpret_cast<HFONT>(SendMessageW(g_app.lblOrcaTitle, WM_GETFONT, 0, 0)), sizeof(orcaFont), &orcaFont);
    GetObjectW(reinterpret_cast<HFONT>(SendMessageW(g_app.lblGuardianTitle, WM_GETFONT, 0, 0)), sizeof(authFont), &authFont);
    check(appFont.lfWeight == FW_NORMAL && orcaFont.lfWeight == FW_NORMAL && authFont.lfWeight == FW_NORMAL,
          "Antigravity, Orca and approval account titles use regular text weight");
    SetFocus(g_app.btnBrowseOrca);
    SendMessageW(hwnd, WM_COMMAND, ID_BTN_APPS, 0);
    check(!g_app.appsOpen && GetFocus() == g_app.btnApps, "collapsing apps moves focus back to disclosure button");
    g_app.preferencesOpen = true;
    g_app.cfg.autostart = true;
    g_app.cfg.autoUpdate = true;
    SyncControlsToUi();
    check((GetWindowLongPtrW(g_app.comboModel, GWL_STYLE) & CBS_DROPDOWNLIST) == CBS_DROPDOWNLIST &&
          SendMessageW(g_app.comboModel, CB_GETCOUNT, 0, 0) == 2 && SendMessageW(g_app.comboEffort, CB_GETCOUNT, 0, 0) == 5,
          "reviewer dropdowns contain two presets and five effort levels");
    check(SendMessageW(g_app.comboModel, CB_GETCURSEL, 0, 0) == 1 && SendMessageW(g_app.comboEffort, CB_GETCURSEL, 0, 0) == 0,
          "reviewer dropdowns select Codex Reviewer and low by default");
    auto comboText = [](HWND combo, int index) {
        const auto len = SendMessageW(combo, CB_GETLBTEXTLEN, index, 0);
        if (len <= 0) return std::wstring{};
        std::wstring text(static_cast<size_t>(len) + 1, L'\0');
        SendMessageW(combo, CB_GETLBTEXT, index, reinterpret_cast<LPARAM>(text.data()));
        text.resize(static_cast<size_t>(len));
        return text;
    };
    check(comboText(g_app.comboModel, 0).find(L"gpt-6-luna") != std::wstring::npos &&
          comboText(g_app.comboModel, 1).find(L"codex-auto-review") != std::wstring::npos &&
          comboText(g_app.comboEffort, 0).find(L"low") != std::wstring::npos,
          "reviewer dropdown strings populate both presets and the low effort label");
    check(rect(g_app.comboModel).bottom < rect(g_app.lblEffort).top &&
          rect(g_app.comboEffort).bottom < rect(g_app.chkDetailedLogs).top,
          "reviewer settings precede logs without overlapping");
    g_app.preferencesOpen = false;
    SyncControlsToUi();
    check(!(GetWindowLongPtrW(g_app.comboModel, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.comboEffort, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.chkDestructiveFuse, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.chkUnattendedMode, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.chkBypassMcpReview, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.btnMcpAllowlist, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.chkDelegateWorkspaceWrites, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.chkDelegateSandboxedCommands, GWL_STYLE) & WS_VISIBLE) &&
          !(GetWindowLongPtrW(g_app.chkDelegateWebSearch, GWL_STYLE) & WS_VISIBLE), "collapsed preferences hide reviewer and preference controls");
    g_app.preferencesOpen = true;
    SyncControlsToUi();
    {
        auto saved = g_app.state;
        JsonValue selection;
        JsonValue::Parse("{\"model\":\"custom/reviewer:v1\",\"effort\":\"max\",\"customModels\":[{\"id\":\"custom/reviewer:v1\",\"displayName\":\"My reviewer\"}]}", selection);
        ReadReviewerState(selection, g_app.state);
        SyncControlsToUi();
        check(SendMessageW(g_app.comboModel, CB_GETCOUNT, 0, 0) == 3 &&
              SendMessageW(g_app.comboModel, CB_GETCURSEL, 0, 0) == 2 && SendMessageW(g_app.comboEffort, CB_GETCURSEL, 0, 0) == 4,
              "reviewer snapshot selects custom model and max effort");
        const auto dialog = CreateDialogParamW(g_app.hInst, MAKEINTRESOURCEW(IDD_MODEL_MANAGER), hwnd, ModelDialogProc, 0);
        check(dialog && SendDlgItemMessageW(dialog, ID_MODEL_LIST, LB_GETCOUNT, 0, 0) == 3 &&
              !IsWindowEnabled(GetDlgItem(dialog, ID_MODEL_REMOVE)), "model manager marks presets and prevents deletion");
        SendDlgItemMessageW(dialog, ID_MODEL_LIST, LB_SETCURSEL, 2, 0);
        SendMessageW(dialog, WM_COMMAND, MAKEWPARAM(ID_MODEL_LIST, LBN_SELCHANGE), 0);
        check(IsWindowEnabled(GetDlgItem(dialog, ID_MODEL_REMOVE)), "model manager permits deleting a custom model");
        check(SaveWindowPreview(dialog, L"model-manager.png"), "model manager renders native dialog preview");
        DestroyWindow(dialog);
        g_app.state = saved;
        SyncControlsToUi();
    }
    SetWindowTextW(g_app.lblAgPath, L"C:\\Users\\Public\\Antigravity\\Antigravity.exe");
    check(SaveWindowPreview(hwnd, L"panel-expanded.png"), "expanded panel renders offscreen preview");
    g_app.state.updateAvailable = true;
    g_app.state.waitingAntigravityExit = true;
    g_app.state.availableUpdate.version = L"999.0.0";
    g_app.state.detailedLogs = true;
    SyncControlsToUi();
    SetWindowTextW(g_app.lblAgPath, L"C:\\Users\\Public\\Antigravity\\Antigravity.exe");
    check(SaveWindowPreview(hwnd, L"panel-update-expanded.png"), "update banner and enabled logging render together");
    g_app.state.updateAvailable = false;
    g_app.state.waitingAntigravityExit = false;
    g_app.state.detailedLogs = false;
    SyncControlsToUi();

    // Verify post-update success & failure banner state and dismissal, plus pending ZIP & status persistence.
    const auto updateTestDir = JoinPath(GetDirectoryName(GetExecutablePath()), L"update-state-tests");
    EnsureDirectoryTree(updateTestDir);
    // The PID alone cannot prove that Windows PowerShell executed the script.
    const auto probe = JoinPath(updateTestDir, L"worker probe");
    EnsureDirectoryTree(probe);
    const auto marker = JoinPath(probe, L"started.txt");
    DeleteFileW(marker.c_str());
    const auto script = JoinPath(probe, L"Apply-Update.ps1");
    CopyFileW(JoinPath(GetDirectoryName(GetExecutablePath()), L"GuardianUpdater.exe").c_str(),
              JoinPath(probe, L"GuardianUpdater.exe").c_str(), FALSE);
    WriteFileUtf8Atomic(script, "param($StartupEvent,$WaitPid,$PackageZip,$ExpectedSha256,$PluginDirectory,$DataDirectory,$StatusFile,$FromVersion,$TargetVersion)\r\n"
                                "$ErrorActionPreference='Stop'\r\n"
                                "Get-FileHash -LiteralPath $PSCommandPath | Out-Null\r\n"
                                "$go=[Threading.EventWaitHandle]::OpenExisting($StartupEvent+'-go')\r\n"
                                "[Threading.EventWaitHandle]::OpenExisting($StartupEvent).Set() | Out-Null\r\n"
                                "if (!$go.WaitOne(20000)) {exit 1}\r\n"
                                "[IO.File]::WriteAllText((Join-Path $DataDirectory 'started.txt'), 'OK')");
    for (auto helper : {L"Review-Mode.ps1", L"Portable.ps1"})
        WriteFileUtf8Atomic(JoinPath(probe, helper), "# fixture");
    std::wstring launchError;
    const bool launched = LaunchApplyUpdate(JoinPath(probe, L"test.zip"), std::wstring(64, L'0'),
        script, probe, probe, false, launchError, PANEL_VERSION_WIDE, L"999.0.0", L"", false);
    const auto probeDeadline = GetTickCount64() + 10000;
    while (launched && !FileExists(marker) && GetTickCount64() < probeDeadline) Sleep(50);
    check(launched && FileExists(marker), "hidden Windows PowerShell runs the staged update script");
    UpdateStatusInfo stWrite;
    stWrite.state = L"succeeded";
    stWrite.fromVersion = L"0.6.7";
    stWrite.targetVersion = PANEL_VERSION_WIDE;
    stWrite.stepIndex = 7;
    stWrite.totalSteps = 7;
    stWrite.percent = 100;
    stWrite.message = L"已成功升级";
    stWrite.detail = L"测试详情";
    stWrite.rolledBack = false;
    stWrite.workerPid = GetCurrentProcessId();
    const auto statusFile = JoinPath(updateTestDir, L"update-status.json");
    check(WriteUpdateStatus(statusFile, stWrite), "update status file writes atomically");
    UpdateStatusInfo stRead;
    check(ReadUpdateStatus(statusFile, stRead) && stRead.state == L"succeeded" &&
          stRead.fromVersion == L"0.6.7" && stRead.targetVersion == PANEL_VERSION_WIDE &&
          stRead.workerPid == GetCurrentProcessId() && !stRead.acknowledged,
          "update status roundtrip preserves all metadata");

    const std::string pendingPayload = "pending-update-zip-content";
    std::wstring pendingSha;
    ComputeBufferSha256Hex(pendingPayload.data(), pendingPayload.size(), pendingSha);
    const auto pendingZip = JoinPath(updateTestDir, L"pending.zip");
    WriteFileUtf8Atomic(pendingZip, pendingPayload);
    UpdateManifest pendingManifest;
    pendingManifest.version = L"999.0.0";
    pendingManifest.assetName = L"pending.zip";
    pendingManifest.sha256 = pendingSha;
    pendingManifest.sizeBytes = pendingPayload.size();
    std::wstring reusedZip;
    check(SavePendingUpdate(updateTestDir, pendingManifest, pendingZip) &&
          LoadVerifiedPendingUpdate(updateTestDir, L"999.0.0", pendingSha, reusedZip) &&
          SamePanelPath(reusedZip, pendingZip) &&
          !LoadVerifiedPendingUpdate(updateTestDir, L"999.0.0", std::wstring(64, L'0'), reusedZip),
          "pending update ZIP cache reuses verified package and rejects hash mismatch");

    const auto selfPids = FindProcessesByPath(GetExecutablePath());
    check(std::find(selfPids.begin(), selfPids.end(), GetCurrentProcessId()) != selfPids.end(),
          "process lookup finds running executable PIDs by path");

    g_app.postUpdateNotice = stRead;
    g_app.postUpdateStatusPath = statusFile;
    SyncControlsToUi();
    GetWindowTextW(g_app.lblUpdateBanner, name, static_cast<int>(std::size(name)));
    check(HasUpdateBanner() && std::wstring(name).find(L"已成功升级") != std::wstring::npos &&
          (GetWindowLongW(g_app.lblUpdateBanner, GWL_STYLE) & WS_VISIBLE) != 0,
          "post-update success notice displays confirmation banner");
    AcknowledgePostUpdateNotice();
    UpdateStatusInfo stAck;
    check(!HasUpdateBanner() && ReadUpdateStatus(statusFile, stAck) && stAck.acknowledged,
          "acknowledging post-update banner hides it and persists acknowledgment");

    g_app.runningAntigravityPids = {1234, 5678};
    g_app.updatePhase = UpdatePhase::Waiting;
    const auto waitNotice = GetUpdateNotice();
    check(waitNotice.showSecondary && waitNotice.detail.find(L"2 个 Antigravity 进程") != std::wstring::npos &&
          waitNotice.detail.find(L"1234") != std::wstring::npos,
          "waiting phase surfaces lingering Antigravity PIDs and force-close action");
    g_app.runningAntigravityPids.clear();
    g_app.waitingForOrca = true;
    const auto orcaWait = GetUpdateNotice();
    check(!orcaWait.showSecondary && orcaWait.body.find(L"agy") != std::wstring::npos,
          "Orca sessions defer updates without a force-close action");
    g_app.waitingForOrca = false;
    g_app.updatePhase = UpdatePhase::Idle;
    g_app.cfg.antigravityPath.clear();
    g_app.cfg.autostart = false;
    SyncStatsToUi();
    GetWindowTextW(g_app.lblStatsCacheRate, name, static_cast<int>(std::size(name)));
    check(std::wstring(name) == L"9.1%" && FormatCacheHitRate(ApprovalStats{}) == L"—",
          "cache hit rate uses cached input divided by total input and handles missing input");
    const auto inputColumn = rect(g_app.lblStatsTokens);
    const auto outputColumn = rect(g_app.lblStatsOutput);
    const auto cacheColumn = rect(g_app.lblStatsCacheRate);
    check(inputColumn.right < outputColumn.left && outputColumn.right < cacheColumn.left &&
          inputColumn.top == outputColumn.top && outputColumn.top == cacheColumn.top,
          "input, output and cache hit rate occupy separate aligned columns");
    GetWindowTextW(g_app.lblLogBadge, name, static_cast<int>(std::size(name)));
    check(std::wstring(name).empty(), "logging disabled has no compact-mode badge");
    GetWindowTextW(g_app.lblVersionInfo, name, static_cast<int>(std::size(name)));
    check(std::wstring(name) == L"v" PANEL_VERSION_WIDE, "settings footer contains only the version number");
    const auto openLogsRect = rect(g_app.btnOpenLogs);
    const auto protectedDelegationRect = rect(g_app.chkProtectedDelegation);
    const auto destructiveFuseRect = rect(g_app.chkDestructiveFuse);
    const auto autostartRect = rect(g_app.chkAutostart);
    check(openLogsRect.bottom < protectedDelegationRect.top && protectedDelegationRect.bottom < destructiveFuseRect.top &&
          destructiveFuseRect.bottom < rect(g_app.chkUnattendedMode).top &&
          rect(g_app.chkUnattendedMode).bottom < rect(g_app.chkBypassMcpReview).top &&
          rect(g_app.chkBypassMcpReview).right < rect(g_app.btnMcpAllowlist).left &&
          rect(g_app.chkBypassMcpReview).bottom < rect(g_app.chkDelegateWorkspaceWrites).top &&
          rect(g_app.chkDelegateWorkspaceWrites).bottom < rect(g_app.chkDelegateSandboxedCommands).top &&
          rect(g_app.chkDelegateSandboxedCommands).bottom < rect(g_app.chkDelegateWebSearch).top &&
          rect(g_app.chkDelegateWebSearch).bottom < autostartRect.top,
          "protected-path, destructive-fuse, and delegation checkboxes fit cleanly between log actions and autostart");
    check(!RuntimeState{}.bypassMcpReview && RuntimeState{}.mcpAllowlist.empty() &&
          !RuntimeState{}.delegateWorkspaceWrites && !RuntimeState{}.delegateSandboxedCommands && !RuntimeState{}.delegateWebSearch,
          "optional MCP and native delegation switches default to disabled");
    {
        const auto saved = g_app.state;
        JsonValue routingDoc;
        JsonValue::Parse(R"({"bypassMcpReview":true,"mcpAllowlist":["mcp_agy-fast_*","cloudflare/docs"],"delegateWorkspaceWrites":true,"delegateSandboxedCommands":true,"delegateWebSearch":true})", routingDoc);
        ReadRoutingPolicyState(routingDoc, g_app.state);
        SyncControlsToUi();
        GetWindowTextW(g_app.btnMcpAllowlist, name, static_cast<int>(std::size(name)));
        check(g_app.state.bypassMcpReview && g_app.state.mcpAllowlist.size() == 2 &&
              g_app.state.delegateWorkspaceWrites && g_app.state.delegateSandboxedCommands && g_app.state.delegateWebSearch &&
              std::wstring(name) == L"MCP 白名单 (2)",
              "routing policy snapshot updates all five controls and MCP allowlist badge");
        const auto mcpDlg = CreateDialogParamW(g_app.hInst, MAKEINTRESOURCEW(IDD_MCP_ALLOWLIST), hwnd, McpAllowlistDialogProc, 0);
        check(mcpDlg && SendDlgItemMessageW(mcpDlg, ID_MCP_LIST, LB_GETCOUNT, 0, 0) == 2 &&
              IsWindowEnabled(GetDlgItem(mcpDlg, ID_MCP_REMOVE)), "MCP allowlist dialog populates entries and enables removal");
        DestroyWindow(mcpDlg);
        g_app.state = saved;
        SyncControlsToUi();
    }
    check(RuntimeState{}.enableDestructiveCommandFuse, "destructive fuse defaults to enabled");
    GetWindowTextW(g_app.chkDestructiveFuse, name, static_cast<int>(std::size(name)));
    check(std::wstring(name) == L"PWS误删保护", "destructive fuse has a concise settings label");
    {
        const auto saved = g_app.state;
        auto deliver = [&](WorkResult result) {
            SendMessageW(hwnd, WM_APP_WORK_DONE, 0, reinterpret_cast<LPARAM>(new WorkResult(std::move(result))));
        };
        auto snapshot = [&]() {
            WorkResult result;
            result.kind = WorkKind::RefreshAll;
            result.ok = true;
            result.snapshot = g_app.state;
            return result;
        };
        auto reply = [&](const char* json) {
            CommandResult cr;
            cr.started = true;
            cr.stdoutUtf8 = json;
            WorkResult result;
            result.kind = WorkKind::ToggleDestructiveFuse;
            result.targetDestructiveFuse = true;
            ReadDestructiveFuseResult(cr, result);
            return result;
        };
        auto offline = reply(R"({"ok":true,"persisted":true,"serviceRunning":false,"liveUpdated":false})");
        auto live = reply(R"({"ok":true,"persisted":true,"serviceRunning":true,"liveUpdated":true})");
        auto unsynced = reply(R"({"ok":true,"persisted":true,"serviceRunning":true,"liveUpdated":false,"liveError":"timeout"})");
        check(offline.ok && live.ok && !offline.destructiveFuseSyncFailed && !live.destructiveFuseSyncFailed &&
              !unsynced.ok && unsynced.destructiveFuseSyncFailed &&
              unsynced.message == L"配置已保存，但未能实时同步到运行中的服务，请稍后重试或重启服务",
              "fuse result distinguishes offline persistence from live synchronization failure");
        check(!reply("{}").ok && !reply("invalid").ok &&
              !reply(R"({"ok":true,"persisted":true,"liveUpdated":false})").ok,
              "fuse result rejects malformed or ambiguous CLI success");
        g_app.state.enableDestructiveCommandFuse = false;
        auto stale = snapshot();
        ++g_app.state.destructiveFuseRevision;
        g_app.busyDestructiveFuse = true;
        auto inFlight = snapshot();
        inFlight.snapshot.enableDestructiveCommandFuse = true;
        deliver(std::move(inFlight));
        check(!g_app.state.enableDestructiveCommandFuse && !IsWindowEnabled(g_app.chkDestructiveFuse),
              "refresh during fuse mutation preserves the current state and disables repeat clicks");
        const auto revision = g_app.state.destructiveFuseRevision;
        g_app.busyAction = true;
        deliver(std::move(offline));
        check(g_app.state.enableDestructiveCommandFuse && g_app.state.destructiveFuseRevision == revision + 1 &&
              !g_app.busyAction && !g_app.busyDestructiveFuse,
              "offline fuse save updates the checkbox and advances its revision");
        deliver(std::move(stale));
        check(g_app.state.enableDestructiveCommandFuse && g_app.state.destructiveFuseRevision == revision + 1,
              "old refresh snapshot cannot overwrite a completed fuse toggle");
        auto fresh = snapshot();
        fresh.snapshot.enableDestructiveCommandFuse = false;
        deliver(std::move(fresh));
        check(!g_app.state.enableDestructiveCommandFuse, "current revision accepts actual service fuse state");

        const auto messages = testMessageBoxCount;
        g_app.busyRefresh = true; // Keep this test entirely local; queue the required refresh.
        deliver(std::move(unsynced));
        check(!g_app.state.enableDestructiveCommandFuse && testMessageBoxCount == messages + 1 &&
              testMessageBoxText.find(L"配置已保存，但未能实时同步") != std::wstring::npos && g_app.destructiveFuseRefreshPending,
              "live fuse sync failure warns, keeps actual state and queues a refresh");
        check(!TakeDestructiveFuseRefresh(), "fuse refresh waits for the active refresh to finish");
        g_app.busyRefresh = false;
        check(TakeDestructiveFuseRefresh() && !TakeDestructiveFuseRefresh(), "fuse failure refresh is consumed exactly once");
        g_app.state = saved;
        SyncControlsToUi();
    }

    check(!RuntimeState{}.unattendedMode, "unattended mode defaults to disabled");
    {
        const auto revision = g_app.state.unattendedModeRevision;
        g_app.busyAction = true;
        SyncControlsToUi();
        check(!IsWindowEnabled(g_app.chkUnattendedMode) && !IsWindowEnabled(g_app.chkDestructiveFuse) &&
              !IsWindowEnabled(g_app.chkDetailedLogs) && !IsWindowEnabled(g_app.chkProtectedDelegation), "shared action slot disables all action checkboxes");
        StartUnattendedModeWorker(true);
        check(!g_app.busyUnattendedMode && g_app.state.unattendedModeRevision == revision, "conflicting unattended worker leaves mutation state unchanged");
        g_app.busyAction = false;
        SyncControlsToUi();
        check(IsWindowEnabled(g_app.chkUnattendedMode) && IsWindowEnabled(g_app.chkDestructiveFuse) &&
              IsWindowEnabled(g_app.chkDetailedLogs) && IsWindowEnabled(g_app.chkProtectedDelegation), "shared action slot release re-enables checkboxes");
    }
    GetWindowTextW(g_app.chkUnattendedMode, name, static_cast<int>(std::size(name)));
    check(std::wstring(name) == L"无人值守", "unattended mode label");
    {
        const auto saved = g_app.state;
        auto deliver = [&](WorkResult result) {
            SendMessageW(hwnd, WM_APP_WORK_DONE, 0, reinterpret_cast<LPARAM>(new WorkResult(std::move(result))));
        };
        auto snapshot = [&]() {
            WorkResult result;
            result.kind = WorkKind::RefreshAll;
            result.ok = true;
            result.snapshot = g_app.state;
            return result;
        };
        auto reply = [&](const char* json) {
            CommandResult cr;
            cr.started = true;
            cr.stdoutUtf8 = json;
            WorkResult result;
            result.kind = WorkKind::ToggleUnattendedMode;
            result.targetUnattendedMode = true;
            ReadUnattendedModeResult(cr, result);
            return result;
        };
        auto offline = reply(R"({"ok":true,"persisted":true,"serviceRunning":false,"liveUpdated":false})");
        auto live = reply(R"({"ok":true,"persisted":true,"serviceRunning":true,"liveUpdated":true})");
        auto unsynced = reply(R"({"ok":true,"persisted":true,"serviceRunning":true,"liveUpdated":false})");
        check(offline.ok && live.ok && !offline.unattendedModeSyncFailed && !live.unattendedModeSyncFailed &&
              !unsynced.ok && unsynced.unattendedModeSyncFailed &&
              unsynced.message == L"配置已保存，但未能实时同步到运行中的服务，请稍后重试或重启服务", "unattended offline and live outcomes");
        check(!reply("{}").ok && !reply("invalid").ok &&
              !reply(R"({"ok":true,"persisted":true,"liveUpdated":false})").ok, "unattended malformed output rejected");
        g_app.state.unattendedMode = false;
        auto stale = snapshot();
        ++g_app.state.unattendedModeRevision;
        g_app.busyUnattendedMode = true;
        auto inFlight = snapshot();
        inFlight.snapshot.unattendedMode = true;
        deliver(std::move(inFlight));
        check(!g_app.state.unattendedMode && !IsWindowEnabled(g_app.chkUnattendedMode), "unattended busy state resists refresh");
        const auto revision = g_app.state.unattendedModeRevision;
        g_app.busyAction = true;
        deliver(std::move(offline));
        check(g_app.state.unattendedMode && g_app.state.unattendedModeRevision == revision + 1 &&
              !g_app.busyAction && !g_app.busyUnattendedMode, "offline unattended save applied");
        deliver(std::move(stale));
        check(g_app.state.unattendedMode && g_app.state.unattendedModeRevision == revision + 1, "stale unattended refresh rejected");
        auto fresh = snapshot();
        fresh.snapshot.unattendedMode = false;
        deliver(std::move(fresh));
        check(!g_app.state.unattendedMode, "fresh unattended service state applied");
        const auto messages = testMessageBoxCount;
        g_app.busyRefresh = true;
        deliver(std::move(unsynced));
        check(!g_app.state.unattendedMode && testMessageBoxCount == messages + 1 &&
              testMessageBoxText.find(L"配置已保存，但未能实时同步") != std::wstring::npos && g_app.unattendedModeRefreshPending,
              "unattended sync failure warns and queues refresh");
        check(!TakeUnattendedModeRefresh(), "unattended refresh waits");
        g_app.busyRefresh = false;
        check(TakeUnattendedModeRefresh() && !TakeUnattendedModeRefresh(), "unattended refresh consumed once");
        g_app.state.serviceRunning = true;
        g_app.state.takeoverEnabled = true;
        g_app.state.updateAvailable = false;
        g_app.state.detailedLogs = false;
        g_app.state.guardianAuthStatus = L"credentials_found";
        g_app.state.unattendedMode = true;
        UpdateTrayAppearance();
        check(std::wstring(g_app.nid.szTip).find(L"无人值守已开启") != std::wstring::npos, "tray displays unattended mode");

        // Host takeover concurrency, offline/unsynced handling, and tray appearance
        check(RuntimeState{}.takeoverAntigravity && RuntimeState{}.takeoverOrca, "host takeovers default to enabled");
        auto hostReply = [&](const char* json, bool isOrca, bool target) {
            CommandResult cr;
            cr.started = true;
            cr.stdoutUtf8 = json;
            WorkResult result;
            result.kind = WorkKind::ToggleHostTakeover;
            result.targetHostIsOrca = isOrca;
            result.targetHostTakeover = target;
            ReadHostTakeoverResult(cr, result);
            return result;
        };
        auto hostOffline = hostReply(R"({"ok":true,"persisted":true,"serviceRunning":false,"liveUpdated":false})", true, false);
        auto hostUnsynced = hostReply(R"({"ok":true,"persisted":true,"serviceRunning":true,"liveUpdated":false})", true, false);
        check(hostOffline.ok && !hostOffline.hostTakeoverSyncFailed &&
              !hostUnsynced.ok && hostUnsynced.hostTakeoverSyncFailed,
              "host takeover offline/live sync results handled properly");
        g_app.state.takeoverOrca = true;
        auto staleHostSnap = snapshot();
        ++g_app.state.hostTakeoverRevision;
        g_app.busyHostTakeover = true;
        auto inFlightHost = snapshot();
        inFlightHost.snapshot.takeoverOrca = false;
        deliver(std::move(inFlightHost));
        check(g_app.state.takeoverOrca && !IsWindowEnabled(g_app.btnTakeoverOrca),
              "host takeover busy state resists stale refresh");
        const auto hostRev = g_app.state.hostTakeoverRevision;
        g_app.busyAction = true;
        deliver(std::move(hostOffline));
        check(!g_app.state.takeoverOrca && g_app.state.hostTakeoverRevision == hostRev + 1 && !g_app.busyHostTakeover,
              "host takeover mutation advances revision");
        deliver(std::move(staleHostSnap));
        check(!g_app.state.takeoverOrca, "stale refresh cannot overwrite completed host takeover");
        g_app.state.takeoverAntigravity = false;
        g_app.state.takeoverOrca = false;
        UpdateTrayAppearance();
        check(g_app.nid.hIcon == g_app.iconGray &&
              std::wstring(g_app.nid.szTip).find(L"宿主接管均已关闭") != std::wstring::npos,
              "tray grays icon and reports when both host takeovers are disabled");

        g_app.state = saved;
        SyncControlsToUi();
    }

    g_app.state.updateAvailable = false;
    g_app.state.availableUpdate = {};
    g_app.updatePhase = UpdatePhase::Checking;
    g_app.busyUpdate = true;
    ShowUpdatePopup(false);
    check(g_app.updatePopup && !IsWindowVisible(g_app.updatePopup) && !IsWindowEnabled(g_app.btnUpdatePopupPrimary) &&
          GetUpdateNotice().title == L"正在检查更新", "checking popup is headless and prevents duplicate actions");
    check((GetWindowLongPtrW(g_app.updatePopup, GWL_STYLE) & WS_CAPTION) == 0 &&
          SavePopupPreview(L"update-checking.png"), "update popup has no system caption and renders offscreen");
    auto finishUpdate = [&](bool ok, bool available, WorkKind kind = WorkKind::CheckAndMaybeUpdate) {
        auto result = std::make_unique<WorkResult>();
        result->kind = kind;
        result->ok = ok;
        result->message = ok ? L"" : L"测试错误：更新服务暂时不可用（HTTP 503）";
        result->snapshot = g_app.state;
        result->snapshot.updateAvailable = available;
        result->snapshot.updateDownloaded = false;
        result->snapshot.waitingAntigravityExit = false;
        result->snapshot.availableUpdate.version = available ? L"999.0.0" : PANEL_VERSION_WIDE;
        g_app.busyUpdate = true;
        SendMessageW(hwnd, WM_APP_WORK_DONE, 0, reinterpret_cast<LPARAM>(result.release()));
    };
    finishUpdate(true, false);
    check(!g_app.busyUpdate && g_app.updatePhase == UpdatePhase::Current && IsWindowEnabled(g_app.btnUpdatePopupPrimary) &&
          GetUpdateNotice().action == UpdateAction::Close && SavePopupPreview(L"update-current.png"),
          "successful current-version result clearly states no update is required");
    finishUpdate(false, false);
    check(g_app.updatePhase == UpdatePhase::CheckFailed && GetUpdateNotice().action == UpdateAction::Check &&
          !GetUpdateNotice().detail.empty() && SavePopupPreview(L"update-error.png"),
          "failed check offers retry and retains diagnostic detail without a native message box");
    g_app.state.pluginInstalled = true;
    finishUpdate(true, true);
    check(g_app.updatePhase == UpdatePhase::Available && GetUpdateNotice().action == UpdateAction::Download &&
          GetUpdateNotice().latestVersion == L"v999.0.0" && SavePopupPreview(L"update-available.png"),
          "new-version result displays both versions and offers download and update");
    g_app.state.pluginInstalled = false;
    SyncUpdatePopup();
    check(GetUpdateNotice().action == UpdateAction::OpenDownloads,
          "portable panel directs users to downloads instead of an unavailable in-place update");
    g_app.busyUpdate = true;
    SendMessageW(hwnd, WM_APP_UPDATE_PROGRESS, 0, 0);
    check(g_app.updatePhase == UpdatePhase::Downloading && !IsWindowEnabled(g_app.btnUpdatePopupPrimary),
          "download progress disables duplicate update requests");
    finishUpdate(false, true, WorkKind::DownloadUpdate);
    check(g_app.updatePhase == UpdatePhase::DownloadFailed && GetUpdateNotice().action == UpdateAction::Download,
          "download failure offers the correct update retry");
    SendMessageW(g_app.updatePopup, WM_COMMAND, IDCANCEL, 0);
    check(!g_app.updatePopup, "Escape dismisses the update popup independently");
    finishUpdate(true, false);
    check(!g_app.updatePopup && !IsWindowVisible(hwnd), "background completion never opens or activates a desktop window");

    // Drive the actual asynchronous checker with an isolated local feed. No
    // Internet, executable launch, installation or user configuration is involved.
    const auto feed = JoinPath(GetDirectoryName(GetExecutablePath()), L"update-feed-fixture");
    EnsureDirectoryTree(feed);
    const std::string payload = "panel-update-test-fixture";
    std::wstring payloadHash;
    ComputeBufferSha256Hex(payload.data(), payload.size(), payloadHash);
    WriteFileUtf8Atomic(JoinPath(feed, L"ui-test.zip"), payload);
    auto writeManifest = [&](const std::wstring& version) {
        return WriteFileUtf8Atomic(JoinPath(feed, L"release-manifest.json"),
            "{\"version\":\"" + WideToUtf8(version) + "\",\"assetName\":\"ui-test.zip\",\"sha256\":\"" +
            WideToUtf8(payloadHash) + "\",\"sizeBytes\":" + std::to_string(payload.size()) + "}");
    };
    auto waitForCheck = [&]() {
        const auto deadline = GetTickCount64() + 10000;
        while (g_app.busyUpdate && GetTickCount64() < deadline) {
            MSG message{};
            while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&message);
            Sleep(5);
        }
        return !g_app.busyUpdate;
    };
    g_app.updateCfg.localFeedDirectory = feed;
    g_app.cfg.autoUpdate = false;
    ShowUpdatePopup(false);
    writeManifest(PANEL_VERSION_WIDE);
    StartCheckUpdateWorker(true);
    check(waitForCheck() && g_app.updatePhase == UpdatePhase::Current && !IsWindowVisible(g_app.updatePopup),
          "real async checker reports current version from the local feed without opening a window");
    writeManifest(L"999.0.0");
    StartCheckUpdateWorker(true);
    check(waitForCheck() && g_app.updatePhase == UpdatePhase::Available && g_app.state.updateAvailable,
          "real async checker propagates an available version to the popup");
    const auto available = CheckForUpdate(g_app.updateCfg, PANEL_VERSION_WIDE);
    std::wstring downloaded, downloadError;
    check(available.ok && DownloadAndVerifyUpdate(g_app.updateCfg, available.manifest, JoinPath(feed, L"staging"), downloaded, downloadError) &&
          FileExists(downloaded), "update package is copied and verified by the actual SHA-256 download path");
    auto corrupt = available.manifest;
    corrupt.sha256 = std::wstring(64, L'0');
    check(!DownloadAndVerifyUpdate(g_app.updateCfg, corrupt, JoinPath(feed, L"corrupt"), downloaded, downloadError),
          "update verifier rejects a package with an incorrect SHA-256");
    WriteFileUtf8Atomic(JoinPath(feed, L"release-manifest.json"), "{");
    StartCheckUpdateWorker(true);
    check(waitForCheck() && g_app.updatePhase == UpdatePhase::CheckFailed && !g_app.updateError.empty() &&
          !IsWindowVisible(g_app.updatePopup), "invalid update feed produces a retryable error with no desktop interruption");
    DestroyWindow(g_app.updatePopup);

    // A short viewport should scroll content while keeping all title bar actions fixed.
    g_app.needsScroll = true;
    SetWindowPos(hwnd, nullptr, 0, 0, Scale(hwnd, kPanelWidth) + GetSystemMetricsForDpi(SM_CXVSCROLL, GetDpiForWindow(hwnd)),
                 Scale(hwnd, 360), SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
    SetPanelScroll(Scale(hwnd, PanelLayout{}.height));
    const auto header = rect(g_app.btnHide);
    const auto last = rect(g_app.btnCheckUpdate);
    RECT client{};
    GetClientRect(hwnd, &client);
    check(g_app.scrollY > 0 && header.top == Scale(hwnd, 7) &&
          last.top >= Scale(hwnd, kHeaderHeight) && last.bottom <= client.bottom,
          "short viewport reaches the final setting and keeps the title bar fixed");
    SetPanelScroll(0);
    HRGN clip = CreateRectRgn(0, 0, 0, 0);
    check(GetWindowRgn(g_app.lblStatus, clip) == ERROR,
          "scrolling back restores unclipped service controls");
    DeleteObject(clip);

    // Exercise the real controls with both layout/font scales without changing
    // the user's Windows display settings. The short viewport forces scrolling.
    for (UINT dpi : {96u, 144u}) {
        testLayoutDpi = dpi;
        RECT suggested{}; GetWindowRect(hwnd, &suggested);
        SendMessageW(hwnd, WM_DPICHANGED, MAKELONG(dpi, dpi), reinterpret_cast<LPARAM>(&suggested));
        g_app.appsOpen = true;
        g_app.preferencesOpen = true;
        SyncControlsToUi();
        {
            const auto agT = rect(g_app.lblAgTitle);
            const auto agS = rect(g_app.btnTakeoverAg);
            const auto agB = rect(g_app.btnBrowseAg);
            const auto orcaT = rect(g_app.lblOrcaTitle);
            const auto orcaS = rect(g_app.btnTakeoverOrca);
            const auto orcaB = rect(g_app.btnBrowseOrca);
            check(agT.right <= agS.left && agS.bottom <= agB.top && agB.bottom < orcaT.top &&
                  orcaT.right <= orcaS.left && orcaS.bottom <= orcaB.top,
                  dpi == 96 ? "100% Antigravity and Orca rows stay separated" : "150% Antigravity and Orca rows stay separated");
        }
        SetWindowPos(hwnd, nullptr, 0, 0, Scale(hwnd, kPanelWidth) + GetSystemMetricsForDpi(SM_CXVSCROLL, dpi),
            Scale(hwnd, 360), SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
        SetPanelScroll(Scale(hwnd, PanelLayout{}.modelLabel - kHeaderHeight - 8));
        check(rect(g_app.comboModel).bottom < rect(g_app.lblEffort).top &&
              rect(g_app.comboEffort).bottom < rect(g_app.chkDetailedLogs).top &&
              rect(g_app.btnModels).bottom <= rect(g_app.chkDetailedLogs).top,
              dpi == 96 ? "100% reviewer controls remain separated in short viewport" : "150% reviewer controls remain separated in short viewport");
        const auto fuseRect = rect(g_app.chkDestructiveFuse);
        HDC fuseDc = GetDC(g_app.chkDestructiveFuse);
        auto oldFuseFont = SelectObject(fuseDc, g_app.fontRegular);
        SIZE fuseText{};
        GetWindowTextW(g_app.chkDestructiveFuse, name, static_cast<int>(std::size(name)));
        GetTextExtentPoint32W(fuseDc, name, static_cast<int>(wcslen(name)), &fuseText);
        SelectObject(fuseDc, oldFuseFont);
        ReleaseDC(g_app.chkDestructiveFuse, fuseDc);
        check(rect(g_app.chkProtectedDelegation).bottom < fuseRect.top && fuseRect.bottom < rect(g_app.chkAutostart).top &&
              fuseText.cx + Scale(hwnd, 28) <= fuseRect.right - fuseRect.left,
              dpi == 96 ? "100% destructive fuse label fits without overlap" : "150% destructive fuse label fits without overlap");
        HDC unattendedDc = GetDC(g_app.chkUnattendedMode);
        auto oldUnattendedFont = SelectObject(unattendedDc, g_app.fontRegular);
        SIZE unattendedText{};
        GetWindowTextW(g_app.chkUnattendedMode, name, static_cast<int>(std::size(name)));
        GetTextExtentPoint32W(unattendedDc, name, static_cast<int>(wcslen(name)), &unattendedText);
        SelectObject(unattendedDc, oldUnattendedFont);
        ReleaseDC(g_app.chkUnattendedMode, unattendedDc);
        auto unattendedRect = rect(g_app.chkUnattendedMode);
        check(fuseRect.bottom < unattendedRect.top && unattendedRect.bottom < rect(g_app.chkAutostart).top &&
              unattendedText.cx + Scale(hwnd, 28) <= unattendedRect.right - unattendedRect.left,
              dpi == 96 ? "100% unattended label fits without overlap" : "150% unattended label fits without overlap");
        SetPanelScroll(Scale(hwnd, PanelLayout{}.height));
        GetClientRect(hwnd, &client);
        check(rect(g_app.btnCheckUpdate).bottom <= client.bottom,
              dpi == 96 ? "100% scrolling reaches preference footer" : "150% scrolling reaches preference footer");

        HDC frameDc = CreateCompatibleDC(nullptr);
        HDC screenDc = GetDC(hwnd);
        const int frameWidth = Scale(hwnd, kPanelWidth) + 8;
        const int frameHeight = Scale(hwnd, 36) + 8;
        HBITMAP frameBitmap = CreateCompatibleBitmap(screenDc, frameWidth, frameHeight);
        ReleaseDC(hwnd, screenDc);
        auto oldBitmap = SelectObject(frameDc, frameBitmap);
        HBRUSH sentinelBrush = CreateSolidBrush(RGB(255, 0, 255));
        const RECT frameBounds{0, 0, frameWidth, frameHeight};
        bool noErase = true, atomicFrames = true, completeFrames = true, hoverTracking = true;
        const auto savedState = g_app.state;
        const bool savedAutostart = g_app.cfg.autostart, savedAutoUpdate = g_app.cfg.autoUpdate;
        // Include all six preference checkboxes and representative other button
        // types, since they share the same hover and owner-draw path.
        for (HWND control : {g_app.chkDetailedLogs, g_app.chkProtectedDelegation, g_app.chkDestructiveFuse,
                             g_app.chkUnattendedMode, g_app.chkBypassMcpReview, g_app.chkDelegateWorkspaceWrites,
                             g_app.chkDelegateSandboxedCommands, g_app.chkDelegateWebSearch, g_app.chkAutostart, g_app.chkAutoUpdate,
                             g_app.btnMcpAllowlist, g_app.btnApprovalTakeover, g_app.btnTakeoverAg, g_app.btnTakeoverOrca,
                             g_app.btnBrowseOrca, g_app.btnApps, g_app.btnPreferences, g_app.btnRefresh}) {
            RECT bounds{};
            GetClientRect(control, &bounds);
            FillRect(frameDc, &frameBounds, sentinelBrush);
            noErase = SendMessageW(control, WM_ERASEBKGND, reinterpret_cast<WPARAM>(frameDc), 0) != 0 &&
                GetPixel(frameDc, 0, 0) == RGB(255, 0, 255) && noErase;
            for (bool checked : {false, true}) {
                g_app.state.detailedLogs = g_app.state.delegateProtectedPaths =
                    g_app.state.enableDestructiveCommandFuse = g_app.state.unattendedMode =
                    g_app.state.bypassMcpReview = g_app.state.delegateWorkspaceWrites =
                    g_app.state.delegateSandboxedCommands = g_app.state.delegateWebSearch =
                    g_app.state.takeoverAntigravity = g_app.state.takeoverOrca = checked;
                g_app.state.takeoverEnabled = checked;
                g_app.cfg.autostart = g_app.cfg.autoUpdate = checked;
                for (UINT state : {0u, static_cast<UINT>(ODS_SELECTED), static_cast<UINT>(ODS_FOCUS), static_cast<UINT>(ODS_DISABLED)}) {
                    for (bool hover : {true, false, true, false}) {
                        SendMessageW(control, hover ? WM_MOUSEMOVE : WM_MOUSELEAVE, 0, MAKELPARAM(2, 2));
                        hoverTracking = (g_app.hoveredControl == (hover ? control : nullptr)) && hoverTracking;
                        DRAWITEMSTRUCT item{};
                        item.CtlType = ODT_BUTTON;
                        item.CtlID = GetDlgCtrlID(control);
                        item.itemAction = ODA_DRAWENTIRE;
                        item.itemState = state;
                        item.hwndItem = control;
                        item.hDC = frameDc;
                        item.rcItem = bounds;
                        OffsetRect(&item.rcItem, 3, 4);
                        FillRect(frameDc, &frameBounds, sentinelBrush);
                        testDrawTarget = frameDc;
                        testDrawProbe = {item.rcItem.left, item.rcItem.top};
                        testDrawInitialPixel = GetPixel(frameDc, testDrawProbe.x, testDrawProbe.y);
                        testSawIntermediateFrame = false;
                        SendMessageW(hwnd, WM_DRAWITEM, item.CtlID, reinterpret_cast<LPARAM>(&item));
                        testDrawTarget = nullptr;
                        atomicFrames = !testSawIntermediateFrame && atomicFrames;
                        completeFrames = GetPixel(frameDc, testDrawProbe.x, testDrawProbe.y) == RGB(255, 255, 255) &&
                            GetPixel(frameDc, 0, 0) == RGB(255, 0, 255) && completeFrames;
                    }
                }
            }
        }
        g_app.state = savedState;
        g_app.cfg.autostart = savedAutostart;
        g_app.cfg.autoUpdate = savedAutoUpdate;
        DeleteObject(sentinelBrush);
        SelectObject(frameDc, oldBitmap);
        DeleteObject(frameBitmap);
        DeleteDC(frameDc);
        check(noErase, dpi == 96 ? "100% owner-drawn controls skip separate background erasure" : "150% owner-drawn controls skip separate background erasure");
        check(atomicFrames && completeFrames && hoverTracking,
              dpi == 96 ? "100% hover, leave, checked, pressed, focus and disabled frames appear without intermediate clearing" :
                          "150% hover, leave, checked, pressed, focus and disabled frames appear without intermediate clearing");
    }
    testLayoutDpi = 0;
    RECT restored{}; GetWindowRect(hwnd, &restored);
    SendMessageW(hwnd, WM_DPICHANGED, 0, reinterpret_cast<LPARAM>(&restored));
    if (interactive) {
        SetWindowPos(hwnd, nullptr, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        SendMessageW(hwnd, WM_COMMAND, ID_BTN_HIDE, 0);
        check(IsWindow(hwnd) && !IsWindowVisible(hwnd) && g_app.preferencesOpen,
              "close hides the window and retains panel state");
        SendMessageW(hwnd, WM_APP_SHOW_EXISTING, 0, 0);
        check(IsWindowVisible(hwnd), "existing-instance open restores the hidden panel");
        SendMessageW(hwnd, WM_COMMAND, IDCANCEL, 0);
        check(!IsWindowVisible(hwnd), "Escape also returns the panel to the tray");

        // Finish the read-only refresh started by the restore path before releasing controls.
        const auto deadline = GetTickCount64() + 10000;
        while ((g_app.busyRefresh || g_app.statsRunning) && GetTickCount64() < deadline) {
            MSG message{};
            while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&message);
            Sleep(10);
        }
        check(!g_app.busyRefresh && !g_app.statsRunning, "restored panel completes its read-only refresh");
    } else {
        SendMessageW(hwnd, WM_COMMAND, ID_BTN_HIDE, 0);
        check(IsWindow(hwnd) && !IsWindowVisible(hwnd) && g_app.preferencesOpen,
              "close keeps the hidden panel alive and retains its state");
        WriteStdoutUtf8("SKIP visible restore and Escape checks; use manual testing or --interactive\n");
    }
    ExitPanelForUpdate();
    check(!IsWindow(hwnd) && !g_app.brandBitmap, "update exit releases bitmap before GDI+ shutdown");
    Gdiplus::GdiplusShutdown(graphicsToken);
    return failed ? 1 : 0;
}
