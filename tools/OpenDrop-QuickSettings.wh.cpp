// ==WindhawkMod==
// @id              opendrop-quick-settings
// @name            OpenDrop in Windows-Schnelleinstellungen (Prototyp)
// @description     Schaltet die Geräte-Sichtbarkeit von OpenDrop über Win+A um
// @version         0.24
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
#include <winrt/Windows.UI.ViewManagement.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Controls.Primitives.h>
#include <winrt/Windows.UI.Xaml.Automation.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <limits>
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
    controls::Grid grid{nullptr};
    controls::Border tile{nullptr};
    controls::Button button{nullptr};
    winrt::event_token click{};
    controls::Button options{nullptr};
    controls::MenuFlyout flyout{nullptr};
    winrt::event_token optionsClick{};
    controls::MenuFlyoutItem lanItem{nullptr};
    controls::MenuFlyoutItem friendsItem{nullptr};
    winrt::event_token lanClick{};
    winrt::event_token friendsClick{};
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

bool TileEnabled() {
    wchar_t localAppData[MAX_PATH];
    if (FAILED(SHGetFolderPathW(nullptr, CSIDL_LOCAL_APPDATA, nullptr, SHGFP_TYPE_CURRENT, localAppData))) {
        return true;
    }
    const auto marker = std::wstring(localAppData) + L"\\OpenDropWindows\\quick-tile-hidden";
    return GetFileAttributesW(marker.c_str()) == INVALID_FILE_ATTRIBUTES;
}

bool StartOpenDropInBackground(BYTE action) {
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
    if (action == 5) command += L" lan";
    if (action == 6) command += L" friends";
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

ToggleResult SendVisibility(BYTE action) {
    if (!TileEnabled()) return ToggleResult::Unavailable;
    static ULONGLONG launchedAt = 0;
    constexpr ULONGLONG StartupGraceMs = 2200;
    const auto now = GetTickCount64();
    if (launchedAt && now - launchedAt < StartupGraceMs) return ToggleResult::Starting;
    wchar_t path[96]{};
    VisibilityPipePath(path);
    const bool confirm = action == 5 || action == 6;
    const DWORD access = GENERIC_WRITE | (confirm ? GENERIC_READ : 0);
    auto openPipe = [&] {
        return CreateFileW(path, access, 0, nullptr, OPEN_EXISTING,
                           SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
    };
    auto pipe = openPipe();
    if (pipe == INVALID_HANDLE_VALUE && GetLastError() == ERROR_PIPE_BUSY &&
        WaitNamedPipeW(path, 80)) {
        pipe = openPipe();
    }
    if (pipe == INVALID_HANDLE_VALUE) {
        DWORD error = GetLastError();
        if (error == ERROR_FILE_NOT_FOUND && StartOpenDropInBackground(action)) {
            launchedAt = now;
            Wh_Log(L"OpenDrop: background start requested");
            return ToggleResult::Starting;
        }
        Wh_Log(L"OpenDrop: visibility pipe unavailable (%lu)", error);
        return ToggleResult::Unavailable;
    }
    DWORD written = 0;
    bool success = WriteFile(pipe, &action, sizeof(action), &written, nullptr) &&
                   written == sizeof(action);
    if (success && confirm) {
        success = false;
        const auto deadline = GetTickCount64() + 120;
        do {
            DWORD available = 0;
            if (!PeekNamedPipe(pipe, nullptr, 0, nullptr, &available, nullptr)) break;
            if (available) {
                BYTE reply = 0;
                success = ReadFile(pipe, &reply, sizeof(reply), &written, nullptr) &&
                    written == sizeof(reply) && reply == (action == 5 ? 17 : 18);
                break;
            }
            Sleep(4);
        } while (GetTickCount64() < deadline);
    }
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
            registration.button.Click(registration.click);
            registration.click = {};
        }
        if (registration.optionsClick.value) registration.options.Click(registration.optionsClick);
        if (registration.flyout) registration.flyout.Hide();
        if (registration.lanClick.value) registration.lanItem.Click(registration.lanClick);
        if (registration.friendsClick.value) registration.friendsItem.Click(registration.friendsClick);
    }
    unsigned removedTiles = 0;
    for (const auto& registration : registrations) {
        if (auto panel = xaml::Media::VisualTreeHelper::GetParent(registration.tile).try_as<controls::Panel>()) {
            uint32_t index;
            if (panel.Children().IndexOf(registration.tile, index)) {
                panel.Children().RemoveAt(index);
                ++removedTiles;
            }
        }
    }
    registrations.clear();
    cleanupComplete = true;
    Wh_Log(L"OpenDrop: cleanup removed=%u", removedTiles);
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

using VisualTree = xaml::Media::VisualTreeHelper;

struct TileLabels {
    controls::TextBlock play{nullptr};
    controls::TextBlock project{nullptr};
};

void FindTileLabels(const xaml::DependencyObject& node, TileLabels& labels, int depth) {
    if (depth < 0 || (labels.play && labels.project)) return;
    if (auto text = node.try_as<controls::TextBlock>()) {
        const auto value = text.Text();
        if (value == L"Wiedergeben" || value == L"Play") labels.play = text;
        if (value == L"Projizieren" || value == L"Project") labels.project = text;
    }
    for (int i = 0, count = VisualTree::GetChildrenCount(node); i < count; ++i) {
        FindTileLabels(VisualTree::GetChild(node, i), labels, depth - 1);
    }
}

bool IsDescendantOf(const xaml::DependencyObject& child, const xaml::DependencyObject& ancestor) {
    for (auto node = VisualTree::GetParent(child); node; node = VisualTree::GetParent(node)) {
        if (node == ancestor) return true;
    }
    return false;
}

bool SlotOccupied(const xaml::DependencyObject& node, const controls::Grid& grid,
                  const controls::Border& tile, double x, double y, double width, double height,
                  int depth) {
    if (depth < 0 || node == tile) return false;
    if (auto element = node.try_as<xaml::FrameworkElement>()) {
        if (element.Visibility() == xaml::Visibility::Collapsed) return false;
        if (element.try_as<controls::Primitives::ButtonBase>() &&
            element.ActualWidth() > 25 && element.ActualHeight() > 25) {
            const auto origin = element.TransformToVisual(grid).TransformPoint({0, 0});
            return origin.X < x + width && origin.X + element.ActualWidth() > x &&
                   origin.Y < y + height && origin.Y + element.ActualHeight() > y;
        }
    }
    for (int i = 0, count = VisualTree::GetChildrenCount(node); i < count; ++i) {
        if (SlotOccupied(VisualTree::GetChild(node, i), grid, tile, x, y, width, height, depth - 1)) {
            return true;
        }
    }
    return false;
}

xaml::FrameworkElement GridChild(const xaml::DependencyObject& child, const controls::Grid& grid) {
    for (auto node = child; node; node = VisualTree::GetParent(node)) {
        if (VisualTree::GetParent(node) == grid) return node.try_as<xaml::FrameworkElement>();
    }
    return nullptr;
}

void FindButtonBounds(const xaml::DependencyObject& node, const controls::Grid& grid,
                      float labelY, winrt::Windows::Foundation::Rect& bounds, int depth) {
    if (depth < 0) return;
    if (auto element = node.try_as<xaml::FrameworkElement>()) {
        if (element.Visibility() == xaml::Visibility::Collapsed) return;
        const auto name = winrt::get_class_name(element);
        if (element.try_as<controls::Primitives::ButtonBase>() ||
            std::wstring_view(name).ends_with(L".QuickActionToggleButton")) {
            const auto origin = element.TransformToVisual(grid).TransformPoint({0, 0});
            const auto width = static_cast<float>(element.ActualWidth());
            const auto height = static_cast<float>(element.ActualHeight());
            if (width >= 25 && height >= 30 && height <= 90 &&
                origin.Y + height <= labelY + 2 && labelY - origin.Y - height < 30) {
                if (bounds.Width == 0) bounds = {origin.X, origin.Y, width, height};
                else if (std::abs(bounds.Y - origin.Y) < 3) {
                    const auto right = std::max(bounds.X + bounds.Width, origin.X + width);
                    bounds.X = std::min(bounds.X, origin.X);
                    bounds.Width = right - bounds.X;
                }
            }
        }
    }
    for (int i = 0, count = VisualTree::GetChildrenCount(node); i < count; ++i) {
        FindButtonBounds(VisualTree::GetChild(node, i), grid, labelY, bounds, depth - 1);
    }
}

void FindColumnReference(const xaml::DependencyObject& node, const controls::Grid& grid,
                         const winrt::Windows::Foundation::Point& target, double labelOffset,
                         winrt::Windows::Foundation::Rect& bounds, int depth) {
    if (depth < 0 || bounds.Width > 0) return;
    if (const auto item = node.try_as<controls::GridViewItem>()) {
        const auto origin = item.TransformToVisual(grid).TransformPoint({0, 0});
        const auto distance = target.Y - origin.Y;
        if (item.Visibility() == xaml::Visibility::Visible && item.ActualWidth() > 55 &&
            std::abs(origin.X - target.X) < 3 && distance > 30 && distance < 180) {
            FindButtonBounds(item, grid, static_cast<float>(origin.Y + labelOffset), bounds, 16);
            bounds.Y += distance;
        }
        return;
    }
    for (int i = 0, count = VisualTree::GetChildrenCount(node); i < count; ++i) {
        FindColumnReference(VisualTree::GetChild(node, i), grid, target, labelOffset, bounds, depth - 1);
    }
}

bool PlaceTileInGrid(const TileLabels& labels, const controls::Grid& grid,
                     const controls::Border& tile, const controls::Button& button,
                     const controls::TextBlock& caption) {
    const auto playItem = GridChild(labels.play, grid);
    const auto projectItem = GridChild(labels.project, grid);
    if (!playItem || !projectItem) return false;
    const auto play = labels.play.TransformToVisual(grid).TransformPoint({0, 0});
    const auto project = labels.project.TransformToVisual(grid).TransformPoint({0, 0});
    winrt::Windows::Foundation::Rect playBounds{}, projectBounds{};
    auto findItem = [](const controls::TextBlock& label) {
        for (auto node = VisualTree::GetParent(label); node; node = VisualTree::GetParent(node)) {
            if (auto item = node.try_as<controls::GridViewItem>()) return item;
        }
        return controls::GridViewItem{nullptr};
    };
    const auto playContainer = findItem(labels.play);
    const auto projectContainer = findItem(labels.project);
    if (playContainer && projectContainer && playContainer != projectContainer) {
        FindButtonBounds(playContainer, grid, play.Y, playBounds, 16);
        FindButtonBounds(projectContainer, grid, project.Y, projectBounds, 16);
    } else if (playItem != projectItem) {
        FindButtonBounds(playItem, grid, play.Y, playBounds, 16);
        FindButtonBounds(projectItem, grid, project.Y, projectBounds, 16);
    }
    const auto labelPitch = (project.X + labels.project.ActualWidth() / 2) -
                            (play.X + labels.play.ActualWidth() / 2);
    if (labelPitch < 65 || labelPitch > 180 || std::abs(play.Y - project.Y) > 8) return false;
    const auto buttonPitch = projectBounds.X - playBounds.X;
    const bool nativeBounds = playBounds.Width >= 55 && projectBounds.Width >= 55 &&
        buttonPitch >= 65 && buttonPitch <= 180 && projectBounds.Width <= buttonPitch &&
        std::abs(playBounds.Y - projectBounds.Y) <= 8;
    const auto pitch = nativeBounds ? buttonPitch : labelPitch;
    double width = nativeBounds ? projectBounds.Width : pitch * .88;
    double height = nativeBounds ? projectBounds.Height : pitch * .44;
    double left = nativeBounds ? projectBounds.X + pitch :
        project.X + labels.project.ActualWidth() / 2 + pitch - width / 2;
    double top = nativeBounds ? projectBounds.Y : project.Y - pitch * .55;

    if (playContainer && projectContainer && playContainer != projectContainer) {
        const auto playCell = playContainer.TransformToVisual(grid).TransformPoint({0, 0});
        const auto projectCell = projectContainer.TransformToVisual(grid).TransformPoint({0, 0});
        const auto cellPitch = projectCell.X - playCell.X;
        if (cellPitch < 65 || cellPitch > 180 || std::abs(projectCell.Y - playCell.Y) > 3) return false;
        const winrt::Windows::Foundation::Point target{projectCell.X + cellPitch, projectCell.Y};
        winrt::Windows::Foundation::Rect reference{};
        FindColumnReference(grid, grid, target, project.Y - projectCell.Y, reference, 24);
        if (reference.Width >= 55 && reference.Width <= cellPitch) {
            left = reference.X;
            top = reference.Y;
            width = reference.Width;
            height = reference.Height;
        } else {
            const auto gutter = std::max(6.0, cellPitch * .055);
            const auto right = std::min<double>(target.X + cellPitch - gutter, grid.ActualWidth());
            left = std::max<double>(target.X + gutter, left);
            width = std::min(width, right - left);
            if (width < 55) return false;
        }
    }
    const auto captionHeight = labels.project.ActualHeight();
    if (left < 0 || top < 0 || left + width > grid.ActualWidth() + 1 ||
        project.Y + captionHeight > grid.ActualHeight() + 1 ||
        SlotOccupied(grid, grid, tile, left + 1, top + 1, width - 2, height - 2, 24)) return false;

    const int row = controls::Grid::GetRow(projectItem);
    const int column = controls::Grid::GetColumn(projectItem) + 1;
    const bool nativeCell = playItem != projectItem && controls::Grid::GetRow(playItem) == row &&
        controls::Grid::GetColumn(playItem) == column - 2 &&
        controls::Grid::GetColumnSpan(projectItem) == 1 &&
        static_cast<unsigned>(column) < grid.ColumnDefinitions().Size();
    const auto parent = VisualTree::GetParent(tile).try_as<controls::Panel>();
    if (parent != grid && parent) {
        uint32_t index;
        if (parent.Children().IndexOf(tile, index)) parent.Children().RemoveAt(index);
    }
    const auto translation = tile.RenderTransform().as<xaml::Media::TranslateTransform>();
    if (nativeCell) {
        controls::Grid::SetRow(tile, row);
        controls::Grid::SetColumn(tile, column);
        controls::Grid::SetColumnSpan(tile, 1);
        controls::Grid::SetRowSpan(tile, controls::Grid::GetRowSpan(projectItem));
        tile.Margin(projectItem.Margin());
        tile.HorizontalAlignment(projectItem.HorizontalAlignment());
        tile.VerticalAlignment(projectItem.VerticalAlignment());
        tile.Width(std::numeric_limits<double>::quiet_NaN());
        tile.Height(std::numeric_limits<double>::quiet_NaN());
        translation.X(0);
        translation.Y(0);
    } else {
        controls::Grid::SetRow(tile, 0);
        controls::Grid::SetColumn(tile, 0);
        controls::Grid::SetColumnSpan(tile, std::max(1u, grid.ColumnDefinitions().Size()));
        controls::Grid::SetRowSpan(tile, std::max(1u, grid.RowDefinitions().Size()));
        tile.Margin(xaml::Thickness{});
        tile.HorizontalAlignment(xaml::HorizontalAlignment::Left);
        tile.VerticalAlignment(xaml::VerticalAlignment::Top);
        tile.Width(width);
        tile.Height(project.Y + captionHeight - top);
        translation.X(left);
        translation.Y(top);
    }
    button.Height(height);
    tile.Child().as<controls::StackPanel>().Children().GetAt(0).as<controls::Grid>().Height(height);
    caption.Margin(xaml::Thickness{0, std::max(0.0, project.Y - top - height), 0, 0});
    caption.FontSize(labels.project.FontSize());
    if (parent != grid) {
        grid.Children().Append(tile);
        Wh_Log(L"OpenDrop: placed beside Project (native grid cell=%d, native button bounds=%d)",
               nativeCell, nativeBounds);
    }
    return true;
}

bool PlaceTile(const controls::Grid& root, const controls::Border& tile,
               const controls::Button& button, const controls::TextBlock& caption, bool logLayout) {
    TileLabels labels;
    FindTileLabels(root, labels, 32);
    if (!labels.play || !labels.project) {
        if (logLayout) Wh_Log(L"OpenDrop: tile labels Play=%d Project=%d",
                              bool(labels.play), bool(labels.project));
        return false;
    }

    // Some Control Center builds scroll with an internal panel, without a ScrollContentPresenter.
    for (auto node = VisualTree::GetParent(labels.project); node && node != root;
         node = VisualTree::GetParent(node)) {
        if (!IsDescendantOf(labels.play, node)) continue;
        const auto name = winrt::get_class_name(node);
        auto grid = node.try_as<controls::Grid>();
        if (logLayout) Wh_Log(L"OpenDrop: common tile ancestor %ls (grid=%d)", name.c_str(), bool(grid));
        if (grid && PlaceTileInGrid(labels, grid, tile, button, caption)) return true;
    }
    return false;
}

void AddOpenDropTile(const controls::Grid& grid) {
    if (stopping) return;
    const DWORD thread = GetCurrentThreadId();
    DWORD expected = 0;
    if (!xamlThread.compare_exchange_strong(expected, thread) && expected != thread) return;
    if (std::any_of(registrations.begin(), registrations.end(), [&](const auto& item) {
        return item.grid == grid;
    })) return;

    controls::Button button;
    button.Padding(xaml::Thickness{});
    button.HorizontalAlignment(xaml::HorizontalAlignment::Stretch);
    button.HorizontalContentAlignment(xaml::HorizontalAlignment::Center);
    button.VerticalContentAlignment(xaml::VerticalAlignment::Center);
    controls::FontIcon icon;
    icon.Glyph(L"\uE896");
    icon.FontSize(16);
    button.Content(icon);
    controls::TextBlock caption;
    caption.Text(L"OpenDrop");
    caption.HorizontalAlignment(xaml::HorizontalAlignment::Center);
    caption.IsHitTestVisible(false);
    controls::Button options;
    options.Padding(xaml::Thickness{});
    options.MinWidth(0);
    options.HorizontalAlignment(xaml::HorizontalAlignment::Stretch);
    options.VerticalAlignment(xaml::VerticalAlignment::Stretch);
    controls::FontIcon chevron;
    chevron.Glyph(L"\uE76C");
    chevron.FontSize(12);
    options.Content(chevron);
    xaml::Automation::AutomationProperties::SetName(options, L"OpenDrop-Sichtbarkeit auswählen");
    controls::MenuFlyout flyout;
    controls::MenuFlyoutItem lanItem;
    lanItem.Text(L"Alle im WLAN");
    controls::MenuFlyoutItem friendsItem;
    friendsItem.Text(L"Nur Freunde");
    flyout.Items().Append(lanItem);
    flyout.Items().Append(friendsItem);
    flyout.Placement(xaml::Controls::Primitives::FlyoutPlacementMode::Top);
    controls::Grid split;
    controls::ColumnDefinition mainColumn;
    mainColumn.Width(xaml::GridLengthHelper::FromValueAndType(1, xaml::GridUnitType::Star));
    controls::ColumnDefinition menuColumn;
    menuColumn.Width(xaml::GridLengthHelper::FromValueAndType(28, xaml::GridUnitType::Pixel));
    split.ColumnDefinitions().Append(mainColumn);
    split.ColumnDefinitions().Append(menuColumn);
    controls::Grid::SetColumn(options, 1);
    button.MinWidth(0);
    split.Children().Append(button);
    split.Children().Append(options);
    controls::StackPanel content;
    content.Children().Append(split);
    content.Children().Append(caption);
    controls::Border tile;
    tile.Name(TileName);
    tile.HorizontalAlignment(xaml::HorizontalAlignment::Left);
    tile.VerticalAlignment(xaml::VerticalAlignment::Top);
    tile.Visibility(xaml::Visibility::Collapsed);
    tile.Child(content);
    tile.RenderTransform(xaml::Media::TranslateTransform());

    registrations.push_back({grid, tile, button});
    try {
        auto& registration = registrations.back();
        registration.options = options;
        registration.flyout = flyout;
        registration.optionsClick = options.Click([flyout](const auto& sender, const auto&) {
            if (stopping) return;
            try {
                const auto button = sender.template as<controls::Button>();
                Wh_Log(L"OpenDrop: visibility menu requested");
                flyout.ShowAt(button);
                Wh_Log(L"OpenDrop: visibility menu opened");
            } catch (...) {
                Wh_Log(L"OpenDrop: visibility menu error 0x%08X", static_cast<unsigned>(winrt::to_hresult()));
            }
        });
        registration.lanItem = lanItem;
        registration.friendsItem = friendsItem;
        auto selectMode = [caption](BYTE mode) {
            if (stopping) return;
            const auto result = SendVisibility(mode);
            Wh_Log(L"OpenDrop: visibility selection %u, result=%d", mode, static_cast<int>(result));
            caption.Text(result == ToggleResult::Unavailable ? L"Keine Antwort" : L"OpenDrop");
        };
        registration.lanClick = lanItem.Click([selectMode](const auto&, const auto&) { selectMode(5); });
        registration.friendsClick = friendsItem.Click([selectMode](const auto&, const auto&) { selectMode(6); });
        registration.click = button.Click([](const winrt::Windows::Foundation::IInspectable& sender,
                                              const xaml::RoutedEventArgs&) {
            if (stopping) return;
            const auto result = SendVisibility(1);
            const auto clicked = sender.as<controls::Button>();
            xaml::Automation::AutomationProperties::SetName(clicked,
                result == ToggleResult::Starting ? L"OpenDrop startet" :
                result == ToggleResult::Unavailable ? L"OpenDrop ist nicht erreichbar" : L"OpenDrop");
        });
        registration.timer = xaml::DispatcherTimer();
        registration.timer.Interval(std::chrono::milliseconds(250));
        registration.tick = registration.timer.Tick(
            [grid, tile, button, options, caption, last = -2, attempts = 0u,
             settings = winrt::Windows::UI::ViewManagement::UISettings(),
             accentBrush = xaml::Media::SolidColorBrush{nullptr}](
                const winrt::Windows::Foundation::IInspectable&,
                const winrt::Windows::Foundation::IInspectable&) mutable {
                if (stopping) return;
                try {
                    if (!TileEnabled()) {
                        tile.Visibility(xaml::Visibility::Collapsed);
                        return;
                    }
                    const bool logLayout = attempts == 7;
                    const bool placed = PlaceTile(grid, tile, button, caption, logLayout);
                    tile.Visibility(placed ? xaml::Visibility::Visible : xaml::Visibility::Collapsed);
                    if (!placed) {
                        if (++attempts == 8) Wh_Log(L"OpenDrop: no free slot inside the tile grid");
                        return;
                    }
                    const int state = ReadVisibility();
                    if (state > 0) {
                        using namespace winrt::Windows::UI::ViewManagement;
                        auto accent = settings.GetColorValue(UIColorType::Accent);
                        const auto lighten = [](uint8_t channel) -> uint8_t {
                            return static_cast<uint8_t>((channel * 72 + 255 * 28 + 50) / 100);
                        };
                        accent.R = lighten(accent.R);
                        accent.G = lighten(accent.G);
                        accent.B = lighten(accent.B);
                        if (!accentBrush || accentBrush.Color() != accent) {
                            accentBrush = xaml::Media::SolidColorBrush{accent};
                            auto hover = accent;
                            hover.R = static_cast<uint8_t>(hover.R + (255 - hover.R) / 8);
                            hover.G = static_cast<uint8_t>(hover.G + (255 - hover.G) / 8);
                            hover.B = static_cast<uint8_t>(hover.B + (255 - hover.B) / 8);
                            const auto hoverBrush = xaml::Media::SolidColorBrush{hover};
                            const auto luminance = 299 * accent.R + 587 * accent.G + 114 * accent.B;
                            const uint8_t contrast = luminance >= 128000 ? 0 : 255;
                            const auto foreground = xaml::Media::SolidColorBrush{
                                winrt::Windows::UI::Color{255, contrast, contrast, contrast}};
                            for (const auto& part : {button, options}) {
                                part.Background(accentBrush);
                                part.Foreground(foreground);
                                part.Resources().Insert(winrt::box_value(L"ButtonBackgroundPointerOver"), hoverBrush);
                                part.Resources().Insert(winrt::box_value(L"ButtonForegroundPointerOver"), foreground);
                            }
                        }
                    } else if (accentBrush) {
                        for (const auto& part : {button, options}) {
                            part.ClearValue(controls::Control::BackgroundProperty());
                            part.ClearValue(controls::Control::ForegroundProperty());
                            part.Resources().Remove(winrt::box_value(L"ButtonBackgroundPointerOver"));
                            part.Resources().Remove(winrt::box_value(L"ButtonForegroundPointerOver"));
                        }
                        accentBrush = nullptr;
                    }
                    if (state == last) return;
                    last = state;
                    xaml::Automation::AutomationProperties::SetName(button,
                        state == 2 ? L"OpenDrop: für Freunde sichtbar" :
                        state == 1 ? L"OpenDrop: im WLAN sichtbar" : L"OpenDrop: Sichtbarkeit aus");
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
        if (registration.optionsClick.value) options.Click(registration.optionsClick);
        if (registration.lanClick.value) lanItem.Click(registration.lanClick);
        if (registration.friendsClick.value) friendsItem.Click(registration.friendsClick);
        registrations.pop_back();
        throw;
    }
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

static void CleanupOnShellThread() {
    DWORD thread = xamlThread;
    if (!thread) {
        cleanupComplete = true;
        Wh_Log(L"OpenDrop: cleanup has no registered tiles");
        return;
    }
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
}

void Wh_ModBeforeUninit() {
    stopping = true;
    CleanupOnShellThread();
}

void Wh_ModUninit() {
    if (!cleanupComplete) CleanupOnShellThread();
    if (!cleanupComplete) {
        // Keep disabled callbacks mapped if the shell's UI thread cannot be reached.
        // The next ShellHost restart releases the module with the visual tree.
        HMODULE pinned;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                           reinterpret_cast<LPCWSTR>(moduleHandle), &pinned);
        Wh_Log(L"OpenDrop: sign out to remove the disabled tile");
    }
}
