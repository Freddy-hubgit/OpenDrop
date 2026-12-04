// ==WindhawkMod==
// @id              opendrop-quick-settings
// @name            OpenDrop in Windows-Schnelleinstellungen (Prototyp)
// @description     Schaltet die Geräte-Sichtbarkeit von OpenDrop über Win+A um
// @version         0.9
// @include         ShellHost.exe
// @architecture    x86-64
// @license         GPL-3.0
// @compilerOptions -lruntimeobject -loleaut32 -lole32 -lshell32
// ==/WindhawkMod==

// SPDX-License-Identifier: GPL-3.0-only
// Control Center discovery approach based on bardelyne's
// https://windhawk.net/mods/per-monitor-brightness

#include <windhawk_utils.h>
#include <shlobj.h>
#undef GetCurrentTime
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Controls.Primitives.h>
#include <winrt/Windows.UI.Xaml.Automation.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <string>
#include <vector>

namespace xaml = winrt::Windows::UI::Xaml;
namespace controls = winrt::Windows::UI::Xaml::Controls;
namespace {
constexpr wchar_t GridName[] = L"L1Grid";
constexpr wchar_t TileName[] = L"OpenDropQuickSettingsPrototype";
std::atomic_bool hookRegistered{false};
std::atomic_bool missingGridLogged{false};
std::atomic_bool navigationLogged{false};
std::atomic_bool stopping{false};
std::atomic<DWORD> xamlThread{0};
std::atomic_bool cleanupComplete{false};
HMODULE moduleHandle;
UINT cleanupMessage;

struct TileRegistration {
    winrt::weak_ref<controls::Grid> grid;
    winrt::weak_ref<controls::Border> tile;
    winrt::weak_ref<controls::RowDefinition> row;
    winrt::weak_ref<controls::Button> button;
    winrt::event_token click{};
    xaml::DispatcherTimer timer{nullptr};
    winrt::event_token tick{};
};
[[clang::no_destroy]] std::vector<TileRegistration> registrations;
using Focus = int(WINAPI*)(void*, void*);
Focus originalFocus;
using Navigate = int(WINAPI*)(void*, int, int);
Navigate originalNavigate;
using Connect = int(WINAPI*)(void*, int, void*);
Connect originalConnect;
decltype(&LoadLibraryExW) originalLoadLibrary;

bool StartOpenDropInBackground() {
    wchar_t localAppData[MAX_PATH];
    if (FAILED(SHGetFolderPathW(nullptr, CSIDL_LOCAL_APPDATA, nullptr, SHGFP_TYPE_CURRENT, localAppData))) {
        return false;
    }
    const std::wstring pointer = std::wstring(localAppData) + L"\\OpenDropWindows\\quick-launch-path.txt";
    auto file = CreateFileW(pointer.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE,
                            nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return false;
    wchar_t buffer[1024]{};
    DWORD length = GetFileSize(file, nullptr);
    DWORD read = 0;
    bool loaded = length > 0 && length < sizeof(buffer) && length % sizeof(wchar_t) == 0 &&
                  ReadFile(file, buffer, length, &read, nullptr) && read == length;
    CloseHandle(file);
    if (!loaded) return false;
    const std::wstring path(buffer, read / sizeof(wchar_t));
    auto separator = path.find_last_of(L"\\/");
    if (path.size() < 3 || path[1] != L':' || path[2] != L'\\' ||
        path.find(L'\0') != std::wstring::npos || path.find(L'"') != std::wstring::npos ||
        separator == std::wstring::npos ||
        _wcsicmp(path.c_str() + separator + 1, L"OpenDrop.Windows.exe") != 0) return false;
    wchar_t drive[] = {path[0], L':', L'\\', L'\0'};
    if (GetDriveTypeW(drive) != DRIVE_FIXED) return false;

    std::wstring command = L"\"" + path + L"\" --quick-background";
    auto directory = path.substr(0, separator);
    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION process{};
    if (!CreateProcessW(path.c_str(), command.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW,
                        nullptr, directory.c_str(), &startup, &process)) {
        Wh_Log(L"OpenDrop: background launch failed (%lu)", GetLastError());
        return false;
    }
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    return true;
}

enum class ToggleResult { Unavailable, Sent, Starting };

void VisibilityPipePath(wchar_t (&path)[96]) {
    DWORD session;
    if (ProcessIdToSessionId(GetCurrentProcessId(), &session)) {
        swprintf_s(path, L"\\\\.\\pipe\\OpenDrop.QuickVisibility.%lu", session);
    }
}

ToggleResult ToggleVisibility() {
    static ULONGLONG launchedAt = 0;
    constexpr ULONGLONG StartupGraceMs = 2200;
    const auto now = GetTickCount64();
    if (launchedAt && now - launchedAt < StartupGraceMs) return ToggleResult::Starting;
    wchar_t path[96]{};
    VisibilityPipePath(path);
    auto pipe = CreateFileW(path, GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                            SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
    if (pipe == INVALID_HANDLE_VALUE) {
        DWORD error = GetLastError();
        if (error == ERROR_FILE_NOT_FOUND && StartOpenDropInBackground()) {
            launchedAt = now;
            Wh_Log(L"OpenDrop: background start requested");
            return ToggleResult::Starting;
        }
        Wh_Log(L"OpenDrop: visibility pipe unavailable (%lu)", error);
        return ToggleResult::Unavailable;
    }
    constexpr BYTE toggle = 1;
    DWORD written = 0;
    const bool success = WriteFile(pipe, &toggle, sizeof(toggle), &written, nullptr) &&
                         written == sizeof(toggle);
    CloseHandle(pipe);
    return success ? ToggleResult::Sent : ToggleResult::Unavailable;
}

int ReadVisibility() {
    wchar_t path[96]{};
    VisibilityPipePath(path);
    auto pipe = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                            SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
    if (pipe == INVALID_HANDLE_VALUE) return GetLastError() == ERROR_FILE_NOT_FOUND ? 0 : -1;
    BYTE command = 4;
    DWORD count = 0;
    int state = -1;
    if (WriteFile(pipe, &command, sizeof(command), &count, nullptr) && count == sizeof(command)) {
        for (int attempt = 0; attempt < 5; ++attempt) {
            DWORD available = 0;
            if (!PeekNamedPipe(pipe, nullptr, 0, nullptr, &available, nullptr)) break;
            if (available) {
                BYTE response = 0;
                if (ReadFile(pipe, &response, sizeof(response), &count, nullptr) &&
                    count == 1 && response >= 16 && response <= 18) state = response - 16;
                break;
            }
            Sleep(4);
        }
    }
    CloseHandle(pipe);
    return state;
}

void RemoveTiles() {
    // Disconnect every handler before touching the shell's layout.
    for (auto& registration : registrations) {
        if (registration.timer) {
            registration.timer.Stop();
            if (registration.tick.value) registration.timer.Tick(registration.tick);
            registration.timer = nullptr;
        }
        if (registration.click.value) {
            if (auto button = registration.button.get()) button.Click(registration.click);
            registration.click = {};
        }
    }
    cleanupComplete = true;
    for (auto& registration : registrations) {
        auto grid = registration.grid.get();
        auto tile = registration.tile.get();
        auto row = registration.row.get();
        if (!grid || !tile || !row) continue;
        auto children = grid.Children();
        auto rows = grid.RowDefinitions();
        uint32_t childIndex, rowIndex;
        if (!children.IndexOf(tile, childIndex) || !rows.IndexOf(row, rowIndex)) continue;
        children.RemoveAt(childIndex);
        const int removed = static_cast<int>(rowIndex);
        for (const auto& child : children) {
            auto element = child.try_as<xaml::FrameworkElement>();
            if (!element) continue;
            const int index = controls::Grid::GetRow(element);
            const int span = controls::Grid::GetRowSpan(element);
            if (index > removed) controls::Grid::SetRow(element, index - 1);
            else if (index < removed && index + span > removed) {
                controls::Grid::SetRowSpan(element, span - 1);
            }
        }
        rows.RemoveAt(rowIndex);
    }
    registrations.clear();
}

LRESULT CALLBACK ReceiveCleanup(int code, WPARAM wParam, LPARAM lParam) {
    if (code == HC_ACTION && reinterpret_cast<CWPSTRUCT*>(lParam)->message == cleanupMessage) {
        try { RemoveTiles(); }
        catch (...) { Wh_Log(L"OpenDrop: could not fully restore the flyout"); }
    }
    return CallNextHookEx(nullptr, code, wParam, lParam);
}

controls::Grid FindGrid(const xaml::DependencyObject& element, int depth) {
    if (auto grid = element.try_as<controls::Grid>(); grid && grid.Name() == GridName) {
        return grid;
    }
    if (depth == 0) return nullptr;
    using Tree = xaml::Media::VisualTreeHelper;
    int count = Tree::GetChildrenCount(element);
    for (int i = 0; i < count; ++i) {
        if (auto grid = FindGrid(Tree::GetChild(element, i), depth - 1)) return grid;
    }
    return nullptr;
}

struct NativeTile {
    winrt::Windows::Foundation::Point origin;
    double width;
    double height;
    bool projector;
};

void CollectNativeTiles(const xaml::DependencyObject& node, const controls::Grid& grid,
                        std::vector<NativeTile>& result, int depth) {
    if (depth < 0 || result.size() >= 30) return;
    if (auto element = node.try_as<xaml::FrameworkElement>()) {
        if (element.Visibility() == xaml::Visibility::Collapsed || element.Name() == TileName) return;
        const auto className = winrt::get_class_name(element);
        if (std::wstring_view(className).ends_with(L".QuickActionToggleButton") &&
            element.ActualWidth() > 45 && element.ActualHeight() > 25) {
            const auto origin = element.TransformToVisual(grid).TransformPoint({0, 0});
            const auto accessibleName = xaml::Automation::AutomationProperties::GetName(element);
            const std::wstring_view name(accessibleName);
            if (origin.X >= 0 && origin.Y >= 0 &&
                origin.X + element.ActualWidth() <= grid.ActualWidth() + 2) {
                result.push_back({origin, element.ActualWidth(), element.ActualHeight(),
                    name.find(L"Projiz") != name.npos || name == L"Cast" || name == L"Project"});
            }
            return;
        }
    }
    using Tree = xaml::Media::VisualTreeHelper;
    for (int i = 0, count = Tree::GetChildrenCount(node); i < count; ++i) {
        CollectNativeTiles(Tree::GetChild(node, i), grid, result, depth - 1);
    }
}

bool PlaceBesideProjector(const controls::Grid& grid, const controls::Border& tile) {
    std::vector<NativeTile> tiles;
    CollectNativeTiles(grid, grid, tiles, 14);
    if (tiles.size() < 5) return false;
    const auto top = std::min_element(tiles.begin(), tiles.end(),
        [](const auto& a, const auto& b) { return a.origin.Y < b.origin.Y; })->origin.Y;
    std::vector<double> columns;
    for (const auto& item : tiles) {
        if (std::abs(item.origin.Y - top) < 6) columns.push_back(item.origin.X);
    }
    std::sort(columns.begin(), columns.end());
    if (columns.size() != 3 || columns[2] - columns[1] < 45) return false;
    const auto explicitProjector = std::find_if(tiles.begin(), tiles.end(),
        [](const auto& item) { return item.projector; });
    auto anchor = explicitProjector;
    if (anchor == tiles.end() && tiles.size() == 5) {
        // The observed Windows layout has two tiles on the second row, with Project second.
        anchor = std::find_if(tiles.begin(), tiles.end(), [&](const auto& item) {
            return item.origin.Y > top + 32 && std::abs(item.origin.X - columns[1]) < 8;
        });
    }
    if (anchor == tiles.end() || std::abs(anchor->origin.X - columns[1]) >= 8) return false;
    const bool occupied = std::any_of(tiles.begin(), tiles.end(), [&](const auto& item) {
        return std::abs(item.origin.Y - anchor->origin.Y) < 8 &&
               std::abs(item.origin.X - columns[2]) < 8;
    });
    if (occupied || columns[2] + anchor->width > grid.ActualWidth() + 2) return false;
    controls::Grid::SetRow(tile, 0);
    tile.VerticalAlignment(xaml::VerticalAlignment::Top);
    tile.Width(anchor->width);
    tile.Height(anchor->height);
    tile.Margin(xaml::Thickness{columns[2], anchor->origin.Y, 0, 0});
    return true;
}

void AddOpenDropTile(const controls::Grid& grid) {
    if (stopping) return;
    DWORD thread = GetCurrentThreadId();
    DWORD expected = 0;
    if (!xamlThread.compare_exchange_strong(expected, thread) && expected != thread) return;
    auto children = grid.Children();
    for (const auto& child : children) {
        if (auto element = child.try_as<xaml::FrameworkElement>();
            element && element.Name() == TileName) return;
    }
    auto rows = grid.RowDefinitions();
    auto columns = grid.ColumnDefinitions();
    if (!rows.Size()) {
        Wh_Log(L"OpenDrop: unexpected Quick Settings grid; skipped");
        return;
    }

    constexpr int TileRow = 1;
    controls::Button button;
    button.Content(winrt::box_value(winrt::hstring{L"OpenDrop"}));
    button.Background(xaml::Media::SolidColorBrush{winrt::Windows::UI::Color{0, 0, 0, 0}});
    button.MinHeight(40);
    button.HorizontalAlignment(xaml::HorizontalAlignment::Stretch);
    button.VerticalAlignment(xaml::VerticalAlignment::Stretch);
    controls::Border tile;
    tile.Name(TileName);
    tile.Background(xaml::Media::SolidColorBrush{winrt::Windows::UI::Color{255, 42, 40, 49}});
    tile.CornerRadius(xaml::CornerRadius{8, 8, 8, 8});
    tile.Margin(xaml::Thickness{24, 4, 12, 8});
    tile.HorizontalAlignment(xaml::HorizontalAlignment::Left);
    tile.Child(button);
    controls::Grid::SetRow(tile, TileRow);
    if (columns.Size() > 1) controls::Grid::SetColumnSpan(tile, columns.Size());

    controls::RowDefinition row;
    row.Height(xaml::GridLengthHelper::FromValueAndType(1, xaml::GridUnitType::Auto));
    struct Placement {
        xaml::FrameworkElement element;
        int row;
        int span;
    };
    std::vector<Placement> placements;
    for (const auto& child : children) {
        if (auto element = child.try_as<xaml::FrameworkElement>()) {
            placements.push_back({element, controls::Grid::GetRow(element), controls::Grid::GetRowSpan(element)});
        }
    }

    registrations.push_back({winrt::make_weak(grid), winrt::make_weak(tile),
                             winrt::make_weak(row), winrt::make_weak(button)});
    try {
        rows.InsertAt(TileRow, row);
        for (const auto& [element, index, span] : placements) {
            if (index >= TileRow) controls::Grid::SetRow(element, index + 1);
            else if (index + span > TileRow) controls::Grid::SetRowSpan(element, span + 1);
        }
        children.Append(tile);
        registrations.back().click = button.Click([](const winrt::Windows::Foundation::IInspectable& sender,
                                                      const xaml::RoutedEventArgs&) {
            if (stopping) return;
            const auto result = ToggleVisibility();
            try {
                auto clicked = sender.as<controls::Button>();
                clicked.Content(winrt::box_value(winrt::hstring{
                    result == ToggleResult::Starting ? L"Startet …" :
                    result == ToggleResult::Sent ? L"OpenDrop" : L"App starten"}));
            } catch (...) { Wh_Log(L"OpenDrop: could not update button label"); }
        });
        auto& registration = registrations.back();
        registration.timer = xaml::DispatcherTimer();
        registration.timer.Interval(std::chrono::milliseconds(600));
        registration.tick = registration.timer.Tick(
            [weakGrid = registration.grid, weakTile = registration.tile,
             weakButton = registration.button, last = -2, placed = false](
                const winrt::Windows::Foundation::IInspectable& sender,
                const winrt::Windows::Foundation::IInspectable&) mutable {
                if (stopping) return;
                try {
                    const auto grid = weakGrid.get();
                    const auto tile = weakTile.get();
                    const auto button = weakButton.get();
                    if (!grid || !tile || !button) {
                        sender.as<xaml::DispatcherTimer>().Stop();
                        return;
                    }
                    if (grid.ActualWidth() < 100 || grid.Visibility() != xaml::Visibility::Visible) return;
                    if (PlaceBesideProjector(grid, tile)) {
                        if (!placed) Wh_Log(L"OpenDrop: placed beside Project");
                        placed = true;
                        tile.Visibility(xaml::Visibility::Visible);
                    } else if (placed) {
                        tile.Visibility(xaml::Visibility::Collapsed);
                    }
                    const int state = ReadVisibility();
                    if (state < 0 || state == last) return;
                    const bool active = state > 0;
                    const winrt::Windows::UI::Color color = active
                        ? winrt::Windows::UI::Color{255, 202, 175, 255}
                        : winrt::Windows::UI::Color{255, 42, 40, 49};
                    const winrt::Windows::UI::Color text = active
                        ? winrt::Windows::UI::Color{255, 37, 24, 57}
                        : winrt::Windows::UI::Color{255, 245, 242, 250};
                    tile.Background(xaml::Media::SolidColorBrush{color});
                    button.Foreground(xaml::Media::SolidColorBrush{text});
                    button.Content(winrt::box_value(winrt::hstring{L"OpenDrop"}));
                    xaml::Automation::AutomationProperties::SetName(button,
                        state == 2 ? L"OpenDrop: für Freunde sichtbar" :
                        state == 1 ? L"OpenDrop: im WLAN sichtbar" : L"OpenDrop: Sichtbarkeit aus");
                    last = state;
                } catch (...) { Wh_Log(L"OpenDrop: tile refresh failed"); }
            });
        registration.timer.Start();
    } catch (...) {
        auto& registration = registrations.back();
        if (registration.timer) {
            registration.timer.Stop();
            if (registration.tick.value) registration.timer.Tick(registration.tick);
        }
        if (registration.click.value) button.Click(registration.click);
        registrations.pop_back();
        uint32_t childIndex, rowIndex;
        if (children.IndexOf(tile, childIndex)) children.RemoveAt(childIndex);
        for (const auto& [element, index, span] : placements) {
            controls::Grid::SetRow(element, index);
            controls::Grid::SetRowSpan(element, span);
        }
        if (rows.IndexOf(row, rowIndex)) rows.RemoveAt(rowIndex);
        throw;
    }
    Wh_Log(L"OpenDrop: direct visibility tile added to L1Grid");
}

void AddLinkFromView(void* self) {
    try {
        xaml::FrameworkElement view{nullptr};
        static_cast<IUnknown*>(self)->QueryInterface(
            winrt::guid_of<xaml::FrameworkElement>(), winrt::put_abi(view));
        if (!view) {
            Wh_Log(L"OpenDrop: Control Center view does not expose FrameworkElement");
            return;
        }
        if (auto grid = FindGrid(view, 8)) AddOpenDropTile(grid);
        else if (!missingGridLogged.exchange(true)) Wh_Log(L"OpenDrop: L1Grid not found");
    } catch (...) {
        Wh_Log(L"OpenDrop: Quick Settings error 0x%08X", static_cast<unsigned>(winrt::to_hresult()));
    }
}

int WINAPI OnFocus(void* self, void* args) {
    int result = originalFocus(self, args);
    if (result >= 0) AddLinkFromView(self);
    return result;
}

int WINAPI OnNavigate(void* self, int focusOptions, int inputDevice) {
    int result = originalNavigate(self, focusOptions, inputDevice);
    if (!navigationLogged.exchange(true)) Wh_Log(L"OpenDrop: L1 navigation invoked");
    if (result >= 0) AddLinkFromView(self);
    return result;
}

int WINAPI OnConnect(void* self, int id, void* target) {
    int result = originalConnect(self, id, target);
    if (result < 0 || !target) return result;
    try {
        // The target is already constructed. The view itself can still be under construction.
        controls::Grid grid{nullptr};
        static_cast<IUnknown*>(target)->QueryInterface(
            winrt::guid_of<controls::Grid>(), winrt::put_abi(grid));
        if (grid && grid.Name() == GridName && grid.RowDefinitions().Size()) {
            AddOpenDropTile(grid);
        }
    } catch (...) {
        Wh_Log(L"OpenDrop: Connect error 0x%08X", static_cast<unsigned>(winrt::to_hresult()));
    }
    return result;
}

void RegisterHook(HMODULE module, bool active) {
    if (!module || hookRegistered.exchange(true)) return;
    WindhawkUtils::SYMBOL_HOOK hooks[] = {{
        {LR"(public: virtual int __cdecl winrt::impl::produce<struct winrt::ControlCenter::implementation::ControlCenterView,struct winrt::Windows::UI::Xaml::Controls::IControlOverrides>::OnGotFocus(void *))"},
        &originalFocus, OnFocus, true,
    }, {
        {LR"(public: virtual int __cdecl winrt::impl::produce<struct winrt::ControlCenter::implementation::ControlCenterView,struct winrt::Windows::UI::Xaml::Markup::IComponentConnector>::Connect(int,void *))"},
        &originalConnect, OnConnect, true,
    }, {
        {LR"(public: virtual int __cdecl winrt::impl::produce<struct winrt::ControlCenter::implementation::ControlCenterView,struct winrt::ControlCenter::IControlCenterView>::InitializeAndNavigateToL1Page(int,int))"},
        &originalNavigate, OnNavigate, true,
    }};
    if (!WindhawkUtils::HookSymbols(module, hooks, ARRAYSIZE(hooks)) ||
        (!originalFocus && !originalConnect && !originalNavigate) ||
        (active && !Wh_ApplyHookOperations())) {
        Wh_Log(L"OpenDrop: Control Center hook is unavailable on this build");
    } else {
        Wh_Log(L"OpenDrop: focus=%d connect=%d navigation=%d",
               originalFocus != nullptr, originalConnect != nullptr, originalNavigate != nullptr);
    }
}

HMODULE WINAPI OnLoadLibrary(LPCWSTR path, HANDLE file, DWORD flags) {
    auto result = originalLoadLibrary(path, file, flags);
    if (!result || !path || hookRegistered.load()) return result;
    const wchar_t* name = path;
    for (auto cursor = path; *cursor; ++cursor) {
        if (*cursor == L'\\' || *cursor == L'/') name = cursor + 1;
    }
    if (_wcsicmp(name, L"ControlCenter.dll") == 0 || _wcsicmp(name, L"ControlCenter") == 0) {
        RegisterHook(GetModuleHandleW(L"ControlCenter.dll"), true);
    }
    return result;
}
}

BOOL Wh_ModInit() {
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                            GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            reinterpret_cast<LPCWSTR>(&Wh_ModInit), &moduleHandle)) return FALSE;
    cleanupMessage = RegisterWindowMessageW(L"OpenDrop_QuickSettings_RemoveTile_06");
    if (!cleanupMessage) return FALSE;
    if (auto module = GetModuleHandleW(L"ControlCenter.dll")) {
        RegisterHook(module, false);
        return TRUE;
    }
    auto kernel = GetModuleHandleW(L"kernelbase.dll");
    if (!kernel) return FALSE;
    auto loadLibrary = reinterpret_cast<decltype(&LoadLibraryExW)>(
        GetProcAddress(kernel, "LoadLibraryExW"));
    return loadLibrary &&
           WindhawkUtils::SetFunctionHook(loadLibrary, OnLoadLibrary, &originalLoadLibrary);
}

void Wh_ModAfterInit() {
    RegisterHook(GetModuleHandleW(L"ControlCenter.dll"), true);
}

void Wh_ModBeforeUninit() {
    stopping = true;
    DWORD thread = xamlThread;
    if (!thread) return;
    if (thread == GetCurrentThreadId()) {
        try { RemoveTiles(); }
        catch (...) { Wh_Log(L"OpenDrop: could not fully restore the flyout"); }
    } else {
        HWND target = nullptr;
        EnumThreadWindows(thread, [](HWND window, LPARAM data) -> BOOL {
            *reinterpret_cast<HWND*>(data) = window;
            return FALSE;
        }, reinterpret_cast<LPARAM>(&target));
        if (target) {
            if (auto hook = SetWindowsHookExW(WH_CALLWNDPROC, ReceiveCleanup, nullptr, thread)) {
                SendMessageW(target, cleanupMessage, 0, 0);
                UnhookWindowsHookEx(hook);
            }
        }
    }
    if (!cleanupComplete) {
        // Keep disabled callbacks mapped if the shell's UI thread cannot be reached.
        // The next ShellHost restart releases the module with the visual tree.
        HMODULE pinned;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                           reinterpret_cast<LPCWSTR>(moduleHandle), &pinned);
        Wh_Log(L"OpenDrop: sign out to remove the disabled tile");
    }
}
