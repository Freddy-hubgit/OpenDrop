// ==WindhawkMod==
// @id              custom-quick-settings-tile
// @name            Eigene Schnelleinstellungen-Kachel
// @description     Eine konfigurierbare Aktionskachel neben „Projizieren“ in Win+A
// @version         0.1.0
// @include         ShellHost.exe
// @architecture    x86-64
// @license         GPL-3.0
// @compilerOptions -lruntimeobject -loleaut32 -lole32 -lshell32
// ==/WindhawkMod==

// ==WindhawkModSettings==
/*
- label: Eigene Aktion
  $name: Kachelname
- glyph: E8B7
  $name: Symbol
  $description: Hex-Code aus Segoe Fluent Icons, zum Beispiel E8B7 für Ordner.
- main:
  - type: folder
    $name: Aktionstyp
    $options:
    - program: Programm
    - folder: Ordner
    - link: Weblink
    - script: Lokales PowerShell-Skript
  - target: '%USERPROFILE%'
    $name: Ziel
    $description: Absoluter Pfad, https://- oder http://-Adresse. Pfade dürfen Umgebungsvariablen enthalten.
  - arguments: ''
    $name: Argumente (nur Programm)
  $name: Hauptaktion
- showMenu: false
  $name: Pfeil für Menüaktionen anzeigen
- menu:
  - - name: Dokumente
      $name: Menüeintrag
    - type: folder
      $name: Aktionstyp
      $options:
      - program: Programm
      - folder: Ordner
      - link: Weblink
      - script: Lokales PowerShell-Skript
    - target: '%USERPROFILE%\Documents'
      $name: Ziel
    - arguments: ''
      $name: Argumente (nur Programm)
  $name: Menüaktionen
  $description: Bis zu 16 Einträge. Leere Namen oder Ziele werden übersprungen.
*/
// ==/WindhawkModSettings==

// SPDX-License-Identifier: GPL-3.0-only
// ShellHost discovery and button measurement adapted from OpenDrop 0.23
// (Freddy-hubgit/OpenDrop, 92dc42c), based on bardelyne's per-monitor-brightness.

#include <windhawk_utils.h>
#include <shellapi.h>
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
#include <list>
#include <string>
#include <vector>

namespace xaml = winrt::Windows::UI::Xaml;
namespace controls = xaml::Controls;
namespace {
using VisualTree = xaml::Media::VisualTreeHelper;
using winrt::Windows::Foundation::Rect;
constexpr wchar_t GridName[] = L"L1Grid";
std::atomic_bool hookRegistered{}, missingGridLogged{}, stopping{}, cleanupComplete{};
std::atomic<DWORD> xamlThread{};
HMODULE moduleHandle;
UINT cleanupMessage;

struct Action {
    std::wstring name, type, target, arguments;
};

struct TileRegistration {
    controls::Grid grid{nullptr};
    controls::Canvas canvas{nullptr};
    controls::StackPanel tile{nullptr};
    controls::Grid split{nullptr};
    controls::Button button{nullptr}, options{nullptr};
    controls::TextBlock caption{nullptr};
    controls::MenuFlyout flyout{nullptr};
    controls::Flyout error{nullptr};
    controls::ScrollViewer scroll{nullptr};
    xaml::DispatcherTimer timer{nullptr};
    winrt::event_token click{}, optionsClick{}, tick{}, viewChanged{}, layoutUpdated{};
    bool scrolling = false;
    std::vector<std::pair<controls::MenuFlyoutItem, winrt::event_token>> menu;
    const wchar_t* lastPlacement = nullptr;
};
[[clang::no_destroy]] std::list<TileRegistration> registrations;
using Focus = int(WINAPI*)(void*, void*);
Focus originalFocus;
using Navigate = int(WINAPI*)(void*, int, int);
Navigate originalNavigate;
using Connect = int(WINAPI*)(void*, int, void*);
Connect originalConnect;
decltype(&LoadLibraryExW) originalLoadLibrary;

std::wstring Setting(const std::wstring& key) {
    auto value = WindhawkUtils::StringSetting::make(L"%ls", key.c_str());
    return std::wstring(static_cast<PCWSTR>(value));
}

Action ReadAction(const std::wstring& key, std::wstring name) {
    return {std::move(name), Setting(key + L".type"), Setting(key + L".target"),
            Setting(key + L".arguments")};
}

bool DrivePath(const std::wstring& path) {
    constexpr std::wstring_view letters = L"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    return path.size() >= 3 && letters.find(path[0]) != letters.npos && path[1] == L':' &&
           path[2] == L'\\' && path.find_first_of(L"\"\r\n") == path.npos;
}

const wchar_t* Launch(const Action& action) {
    if (action.target.empty()) return L"In Windhawk ein Ziel für die Aktion eintragen.";
    std::wstring target = action.target;
    std::wstring arguments;
    std::wstring directory;
    if (action.type == L"link") {
        const auto scheme = target.starts_with(L"https://") ? 8u :
                            target.starts_with(L"http://") ? 7u : 0u;
        if (!scheme || scheme >= target.size() || target[scheme] == L'/' ||
            target.find_first_of(L" \t\r\n\"") != target.npos)
            return L"Eine vollständige HTTP- oder HTTPS-Adresse angeben.";
    } else {
        const DWORD size = ExpandEnvironmentStringsW(target.c_str(), nullptr, 0);
        std::wstring expanded(size, L'\0');
        if (!size || ExpandEnvironmentStringsW(target.c_str(), expanded.data(), size) != size)
            return L"Der Zielpfad konnte nicht gelesen werden.";
        expanded.resize(size - 1);
        target = std::move(expanded);
        if (!DrivePath(target)) return L"Einen absoluten Laufwerkspfad angeben.";
        const DWORD attributes = GetFileAttributesW(target.c_str());
        if (attributes == INVALID_FILE_ATTRIBUTES) return L"Das Ziel wurde nicht gefunden.";
        if (action.type == L"folder") {
            if (!(attributes & FILE_ATTRIBUTE_DIRECTORY)) return L"Einen Ordner als Ziel angeben.";
        } else {
            if (attributes & FILE_ATTRIBUTE_DIRECTORY) return L"Eine Datei als Ziel angeben.";
            const auto dot = target.find_last_of(L'.');
            const wchar_t* extension = dot == target.npos ? L"" : target.c_str() + dot;
            const auto slash = target.find_last_of(L'\\');
            directory = target.substr(0, std::max<size_t>(3, slash));
            if (action.type == L"program") {
                if (_wcsicmp(extension, L".exe") != 0) return L"Eine EXE-Datei als Ziel angeben.";
                arguments = action.arguments;
            } else if (action.type == L"script") {
                wchar_t drive[] = {target[0], L':', L'\\', L'\0'};
                if (_wcsicmp(extension, L".ps1") != 0 || GetDriveTypeW(drive) != DRIVE_FIXED)
                    return L"Eine lokale PS1-Datei auf einem Festlaufwerk angeben.";
                wchar_t system[MAX_PATH]{};
                const UINT length = GetSystemDirectoryW(system, ARRAYSIZE(system));
                if (!length || length >= ARRAYSIZE(system)) return L"Windows PowerShell wurde nicht gefunden.";
                arguments = L"-NoProfile -File \"" + target + L"\"";
                target = std::wstring(system) + L"\\WindowsPowerShell\\v1.0\\powershell.exe";
            } else {
                return L"Den Aktionstyp in Windhawk prüfen.";
            }
        }
    }

    SHELLEXECUTEINFOW execute{};
    execute.cbSize = sizeof(execute);
    execute.fMask = SEE_MASK_FLAG_NO_UI | SEE_MASK_NOASYNC;
    execute.lpVerb = L"open";
    execute.lpFile = target.c_str();
    execute.lpParameters = arguments.empty() ? nullptr : arguments.c_str();
    execute.lpDirectory = directory.empty() ? nullptr : directory.c_str();
    execute.nShow = SW_SHOWNORMAL;
    if (ShellExecuteExW(&execute)) return nullptr;
    const auto code = GetLastError();
    Wh_Log(L"Quick Settings: action launch failed (%lu)", code);
    if (code == ERROR_ACCESS_DENIED) return L"Windows hat den Zugriff verweigert.";
    if (code == ERROR_NO_ASSOCIATION) return L"Für dieses Ziel ist keine Standard-App eingerichtet.";
    return L"Windows konnte die Aktion nicht starten.";
}

void RunAction(TileRegistration& entry, const Action& action) noexcept {
    if (stopping || entry.tile.Visibility() != xaml::Visibility::Visible) return;
    try {
        entry.error.Hide();
        if (const auto message = Launch(action)) {
            Wh_Log(L"Quick Settings: %ls", message);
            controls::TextBlock text;
            text.Text(message);
            text.TextWrapping(xaml::TextWrapping::Wrap);
            text.MaxWidth(250);
            entry.error.Content(text);
            entry.error.ShowAt(entry.button);
        }
    } catch (...) {
        Wh_Log(L"Quick Settings: action error 0x%08X", static_cast<unsigned>(winrt::to_hresult()));
    }
}

void RemoveTile(TileRegistration& entry) {
    if (entry.timer && entry.tick.value) {
        entry.timer.Stop();
        entry.timer.Tick(entry.tick);
    }
    if (entry.click.value) entry.button.Click(entry.click);
    if (entry.layoutUpdated.value) entry.grid.LayoutUpdated(entry.layoutUpdated);
    if (entry.viewChanged.value) entry.scroll.ViewChanged(entry.viewChanged);
    if (entry.optionsClick.value) entry.options.Click(entry.optionsClick);
    for (const auto& [item, click] : entry.menu) {
        if (click.value) item.Click(click);
    }
    if (entry.flyout) entry.flyout.Hide();
    if (entry.error) entry.error.Hide();
    uint32_t index;
    if (entry.canvas && entry.grid.Children().IndexOf(entry.canvas, index)) {
        entry.grid.Children().RemoveAt(index);
    }
}

void RemoveTiles() {
    const auto count = registrations.size();
    for (auto& entry : registrations) RemoveTile(entry);
    registrations.clear();
    cleanupComplete = true;
    Wh_Log(L"Quick Settings: cleanup removed=%zu", count);
}

LRESULT CALLBACK ReceiveCleanup(int code, WPARAM wParam, LPARAM lParam) {
    if (code == HC_ACTION && reinterpret_cast<CWPSTRUCT*>(lParam)->message == cleanupMessage) {
        try { RemoveTiles(); }
        catch (...) { Wh_Log(L"Quick Settings: cleanup failed"); }
    }
    return CallNextHookEx(nullptr, code, wParam, lParam);
}

Rect Bounds(const xaml::FrameworkElement& element, const controls::Grid& root) {
    return element.TransformToVisual(root).TransformBounds(
        {0, 0, static_cast<float>(element.ActualWidth()), static_cast<float>(element.ActualHeight())});
}

bool Contains(Rect outer, Rect inner) {
    constexpr float tolerance = 0.5f;
    return inner.Width > 0 && inner.Height > 0 &&
           inner.X >= outer.X - tolerance && inner.Y >= outer.Y - tolerance &&
           inner.X + inner.Width <= outer.X + outer.Width + tolerance &&
           inner.Y + inner.Height <= outer.Y + outer.Height + tolerance;
}

bool Overlap(Rect a, Rect b) {
    return a.Width > 0 && a.Height > 0 && b.Width > 0 && b.Height > 0 &&
           a.X + a.Width > b.X + 1 && b.X + b.Width > a.X + 1 &&
           a.Y + a.Height > b.Y + 1 && b.Y + b.Height > a.Y + 1;
}

template<typename T>
T Ancestor(const xaml::DependencyObject& child) {
    for (auto node = VisualTree::GetParent(child); node; node = VisualTree::GetParent(node)) {
        if (auto match = node.try_as<T>()) return match;
    }
    return nullptr;
}

bool HasPaginatedParent(const controls::GridView& view, const controls::Grid& root) {
    for (xaml::DependencyObject node = view; node && node != root; node = VisualTree::GetParent(node)) {
        if (winrt::get_class_name(node) == L"ControlCenter.PaginatedGridView") return true;
    }
    return false;
}

bool OtherButtonOverlaps(const xaml::DependencyObject& node, const TileRegistration& entry,
                         const controls::GridView& native, Rect target, int depth) {
    if (node == native || node == entry.canvas || depth < 0) return false;
    if (auto element = node.try_as<xaml::FrameworkElement>()) {
        if (element.Visibility() == xaml::Visibility::Collapsed) return false;
        if (element.try_as<controls::Primitives::ButtonBase>() &&
            Overlap(Bounds(element, entry.grid), target)) return true;
    }
    for (int i = 0, count = VisualTree::GetChildrenCount(node); i < count; ++i) {
        if (OtherButtonOverlaps(VisualTree::GetChild(node, i), entry, native, target, depth - 1))
            return true;
    }
    return false;
}

struct TileLabels {
    controls::TextBlock play{nullptr}, project{nullptr};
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



void Refresh(TileRegistration& entry) noexcept;

const wchar_t* Place(TileRegistration& entry) {
    const auto& root = entry.grid;
    if (!root.IsLoaded() || !root.XamlRoot() || !root.XamlRoot().IsHostVisible())
        return L"Win+A ist geschlossen";

    TileLabels labels;
    FindTileLabels(root, labels, 32);
    if (!labels.project || !labels.play) return L"„Projizieren“ oder „Wiedergeben“ nicht im visuellen Raster";

    const auto project = Ancestor<controls::GridViewItem>(labels.project);
    const auto play = Ancestor<controls::GridViewItem>(labels.play);
    if (!project || !play || project == play) return L"Native Kachelcontainer nicht erkannt";
    const auto view = Ancestor<controls::GridView>(project);
    const auto wrap = Ancestor<controls::ItemsWrapGrid>(project);
    if (!view || !wrap || Ancestor<controls::ItemsWrapGrid>(play) != wrap ||
        view.ItemsPanelRoot() != wrap || !HasPaginatedParent(view, root))
        return L"GridView mit ItemsWrapGrid unter PaginatedGridView nicht erkannt";

    const auto scroll = Ancestor<controls::ScrollViewer>(wrap);
    const auto presenter = Ancestor<controls::ScrollContentPresenter>(wrap);
    if (!scroll || !presenter) return L"Scroll-Viewport nicht erkannt";
    if (entry.scroll != scroll) {
        if (entry.viewChanged.value) entry.scroll.ViewChanged(entry.viewChanged);
        entry.viewChanged = {};
        entry.scroll = scroll;
        entry.scrolling = false;
        entry.viewChanged = scroll.ViewChanged([&entry](const auto&, const auto& args) {
            entry.scrolling = args.IsIntermediate();
            Refresh(entry);
        });
    }
    if (entry.scrolling) return L"Native Kacheln werden gescrollt";

    const Rect projectCell = Bounds(project, root);
    const Rect playCell = Bounds(play, root);
    const Rect viewport = Bounds(presenter, root);
    if (!Contains(viewport, projectCell) || !Contains(viewport, playCell))
        return L"Ankerkacheln außerhalb des sichtbaren Scrollbereichs";
    const auto pitch = projectCell.X - playCell.X;
    if (pitch < 65 || pitch > 180 || std::abs(projectCell.Y - playCell.Y) > 2 ||
        projectCell.Width > pitch + 1)
        return L"Spaltenabstand neben „Projizieren“ nicht erkannt";

    auto targetCell = projectCell;
    targetCell.X += pitch;
    if (!Contains(viewport, targetCell)) return L"Rechts neben „Projizieren“ liegt keine sichtbare Zelle";

    for (auto item : view.Items()) {
        auto container = view.ContainerFromItem(item).try_as<controls::GridViewItem>();
        if (container && container.Visibility() == xaml::Visibility::Visible &&
            Overlap(Bounds(container, root), targetCell))
            return L"Zelle rechts neben „Projizieren“ ist belegt";
    }
    for (const auto& child : wrap.Children()) {
        if (auto container = child.try_as<controls::GridViewItem>();
            container && container.Visibility() == xaml::Visibility::Visible &&
            Overlap(Bounds(container, root), targetCell))
            return L"Zelle rechts neben „Projizieren“ ist belegt";
    }

    const auto label = Bounds(labels.project, root);
    Rect button{};
    FindButtonBounds(project, root, label.Y, button, 16);
    if (button.Width < 55 || button.Height < 30 || !Contains(projectCell, button) ||
        label.Y + label.Height <= button.Y + button.Height)
        return L"Native Maße für Schaltfläche und Beschriftung fehlen";
    button.X += pitch;
    const Rect tile{button.X, button.Y, button.Width, label.Y + label.Height - button.Y};
    if (!Contains(targetCell, tile) || !Contains(viewport, tile))
        return L"Kachel passt nicht vollständig in die freie Zelle";
    if (OtherButtonOverlaps(root, entry, view, targetCell, 32))
        return L"Ein anderes Bedienelement belegt die freie Zelle";

    const auto canvas = Bounds(entry.canvas, root);
    if (!Contains(canvas, tile)) return L"Kachel liegt außerhalb der Zeichenfläche";
    const double left = tile.X - canvas.X;
    const double top = tile.Y - canvas.Y;
    if (controls::Canvas::GetLeft(entry.tile) != left) controls::Canvas::SetLeft(entry.tile, left);
    if (controls::Canvas::GetTop(entry.tile) != top) controls::Canvas::SetTop(entry.tile, top);
    if (entry.tile.Width() != tile.Width) entry.tile.Width(tile.Width);
    if (entry.split.Height() != button.Height) entry.split.Height(button.Height);
    const double spacing = std::max(0.0f, label.Y - tile.Y - button.Height);
    if (entry.caption.Margin().Top != spacing) entry.caption.Margin({0, spacing, 0, 0});
    if (entry.caption.FontSize() != labels.project.FontSize())
        entry.caption.FontSize(labels.project.FontSize());
    return nullptr;
}

void Refresh(TileRegistration& entry) noexcept {
    if (stopping) return;
    try {
        const wchar_t* reason = Place(entry);
        const auto visibility = reason ? xaml::Visibility::Collapsed : xaml::Visibility::Visible;
        if (entry.tile.Visibility() != visibility) {
            entry.tile.Visibility(visibility);
            if (reason) {
                if (entry.flyout) entry.flyout.Hide();
                entry.error.Hide();
            }
        }
        if (reason != entry.lastPlacement) {
            Wh_Log(L"Quick Settings: %ls", reason ? reason : L"Kachel rechts neben „Projizieren“ sichtbar");
            entry.lastPlacement = reason;
        }
    } catch (...) {
        Wh_Log(L"Quick Settings: layout error 0x%08X", static_cast<unsigned>(winrt::to_hresult()));
        try { entry.tile.Visibility(xaml::Visibility::Collapsed); } catch (...) {}
    }
}

controls::FontIcon Icon(wchar_t glyph, double size) {
    controls::FontIcon icon;
    const wchar_t text[] = {glyph, 0};
    icon.Glyph(text);
    icon.FontFamily(xaml::Media::FontFamily(L"Segoe Fluent Icons"));
    icon.FontSize(size);
    return icon;
}

wchar_t ReadGlyph() {
    const auto value = Setting(L"glyph");
    const auto hex = value.starts_with(L"U+") || value.starts_with(L"0x") ? value.substr(2) : value;
    if (hex.empty() || hex.size() > 4 || hex.find_first_not_of(L"0123456789abcdefABCDEF") != hex.npos)
        return L'\uE8B7';
    const auto code = std::stoul(hex, nullptr, 16);
    return code >= 32 && (code < 0xD800 || code > 0xDFFF) ? static_cast<wchar_t>(code) : L'\uE8B7';
}

void AddCustomTile(const controls::Grid& grid) {
    if (stopping) return;
    const DWORD thread = GetCurrentThreadId();
    DWORD expected = 0;
    if (!xamlThread.compare_exchange_strong(expected, thread) && expected != thread) return;
    if (std::any_of(registrations.begin(), registrations.end(), [&](const auto& item) {
        return item.grid == grid;
    })) return;

    auto& entry = registrations.emplace_back();
    entry.grid = grid;
    try {
        auto label = Setting(L"label");
        if (label.empty()) label = L"Eigene Aktion";
        entry.canvas = controls::Canvas();
        entry.canvas.Name(L"CustomQuickSettingsOverlay");
        controls::Grid::SetRowSpan(entry.canvas, std::max(1u, grid.RowDefinitions().Size()));
        controls::Grid::SetColumnSpan(entry.canvas, std::max(1u, grid.ColumnDefinitions().Size()));
        controls::Canvas::SetZIndex(entry.canvas, 10);

        entry.tile = controls::StackPanel();
        entry.tile.Visibility(xaml::Visibility::Collapsed);
        entry.split = controls::Grid();
        entry.button = controls::Button();
        entry.button.Content(Icon(ReadGlyph(), 16));
        entry.button.MinWidth(0);
        entry.button.MinHeight(0);
        entry.button.Padding({});
        entry.button.HorizontalAlignment(xaml::HorizontalAlignment::Stretch);
        entry.button.VerticalAlignment(xaml::VerticalAlignment::Stretch);
        xaml::Automation::AutomationProperties::SetName(entry.button, label);
        entry.split.Children().Append(entry.button);
        entry.click = entry.button.Click([&entry, action = ReadAction(L"main", label)](const auto&, const auto&) {
            RunAction(entry, action);
        });

        if (Wh_GetIntSetting(L"showMenu")) {
            entry.flyout = controls::MenuFlyout();
            entry.menu.reserve(16);
            for (int index = 0; index < 16; ++index) {
                const auto key = L"menu[" + std::to_wstring(index) + L"]";
                auto action = ReadAction(key, Setting(key + L".name"));
                if (action.name.empty() || action.target.empty()) continue;
                controls::MenuFlyoutItem item;
                item.Text(action.name);
                auto& binding = entry.menu.emplace_back(item, winrt::event_token{});
                binding.second = item.Click([&entry, action = std::move(action)](const auto&, const auto&) {
                    RunAction(entry, action);
                });
                entry.flyout.Items().Append(item);
            }
            if (!entry.menu.empty()) {
                entry.options = controls::Button();
                entry.options.Content(Icon(L'\uE76C', 12));
                entry.options.MinWidth(0);
                entry.options.MinHeight(0);
                entry.options.Padding({});
                entry.options.HorizontalAlignment(xaml::HorizontalAlignment::Stretch);
                entry.options.VerticalAlignment(xaml::VerticalAlignment::Stretch);
                xaml::Automation::AutomationProperties::SetName(entry.options, label + L": weitere Aktionen");
                controls::ColumnDefinition mainColumn;
                mainColumn.Width(xaml::GridLengthHelper::FromValueAndType(1, xaml::GridUnitType::Star));
                controls::ColumnDefinition menuColumn;
                menuColumn.Width(xaml::GridLengthHelper::FromValueAndType(28, xaml::GridUnitType::Pixel));
                entry.split.ColumnDefinitions().Append(mainColumn);
                entry.split.ColumnDefinitions().Append(menuColumn);
                controls::Grid::SetColumn(entry.options, 1);
                entry.split.Children().Append(entry.options);
                entry.optionsClick = entry.options.Click([&entry](const auto&, const auto&) {
                    if (stopping || entry.tile.Visibility() != xaml::Visibility::Visible) return;
                    try { entry.flyout.ShowAt(entry.options); }
                    catch (...) { Wh_Log(L"Quick Settings: action menu could not be opened"); }
                });
            }
        }
        entry.error = controls::Flyout();
        entry.caption = controls::TextBlock();
        entry.caption.Text(label);
        entry.caption.TextTrimming(xaml::TextTrimming::CharacterEllipsis);
        entry.caption.TextAlignment(xaml::TextAlignment::Center);
        entry.caption.IsHitTestVisible(false);
        entry.tile.Children().Append(entry.split);
        entry.tile.Children().Append(entry.caption);
        entry.canvas.Children().Append(entry.tile);
        grid.Children().Append(entry.canvas);
        entry.layoutUpdated = grid.LayoutUpdated([&entry](const auto&, const auto&) { Refresh(entry); });
        entry.timer = xaml::DispatcherTimer();
        entry.timer.Interval(std::chrono::milliseconds(125));
        entry.tick = entry.timer.Tick([&entry](const auto&, const auto&) { Refresh(entry); });
        entry.timer.Start();
    } catch (...) {
        RemoveTile(entry);
        registrations.pop_back();
        throw;
    }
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

void AddTileFromView(void* self) {
    try {
        xaml::FrameworkElement view{nullptr};
        static_cast<IUnknown*>(self)->QueryInterface(
            winrt::guid_of<xaml::FrameworkElement>(), winrt::put_abi(view));
        if (!view) {
            Wh_Log(L"Quick Settings: Control Center view does not expose FrameworkElement");
            return;
        }
        if (auto grid = FindGrid(view, 8)) AddCustomTile(grid);
        else if (!missingGridLogged.exchange(true)) Wh_Log(L"Quick Settings: L1Grid not found");
    } catch (...) {
        Wh_Log(L"Quick Settings: Quick Settings error 0x%08X", static_cast<unsigned>(winrt::to_hresult()));
    }
}

int WINAPI OnFocus(void* self, void* args) {
    int result = originalFocus(self, args);
    if (result >= 0) AddTileFromView(self);
    return result;
}

int WINAPI OnNavigate(void* self, int focusOptions, int inputDevice) {
    int result = originalNavigate(self, focusOptions, inputDevice);
    if (result >= 0) AddTileFromView(self);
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
            AddCustomTile(grid);
        }
    } catch (...) {
        Wh_Log(L"Quick Settings: Connect error 0x%08X", static_cast<unsigned>(winrt::to_hresult()));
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
        Wh_Log(L"Quick Settings: Control Center hook is unavailable on this build");
    } else {
        Wh_Log(L"Quick Settings: focus=%d connect=%d navigation=%d",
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
    cleanupMessage = RegisterWindowMessageW(L"Custom_QuickSettings_RemoveTile_01");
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
        Wh_Log(L"Quick Settings: cleanup has no registered tiles");
        return;
    }
    if (thread == GetCurrentThreadId()) {
        try { RemoveTiles(); }
        catch (...) { Wh_Log(L"Quick Settings: could not fully restore the flyout"); }
    } else {
        HWND target = nullptr;
        EnumThreadWindows(thread, [](HWND window, LPARAM data) -> BOOL {
            *reinterpret_cast<HWND*>(data) = window;
            return FALSE;
        }, reinterpret_cast<LPARAM>(&target));
        if (target) {
            if (auto hook = SetWindowsHookExW(WH_CALLWNDPROC, ReceiveCleanup, nullptr, thread)) {
                SendMessageTimeoutW(target, cleanupMessage, 0, 0, SMTO_ABORTIFHUNG, 3000, nullptr);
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
        Wh_Log(L"Quick Settings: UI thread unavailable during disable; restart ShellHost to remove the overlay");
    }
}

void Wh_ModSettingsChanged(BOOL* reload) { *reload = TRUE; }
