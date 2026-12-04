// ==WindhawkMod==
// @id              opendrop-quick-settings
// @name            OpenDrop in Windows-Schnelleinstellungen (Prototyp)
// @description     Schaltet die Geräte-Sichtbarkeit von OpenDrop über Win+A um
// @version         0.5
// @include         ShellHost.exe
// @architecture    x86-64
// @license         GPL-3.0
// @compilerOptions -lruntimeobject -loleaut32
// ==/WindhawkMod==

// SPDX-License-Identifier: GPL-3.0-only
// Control Center discovery approach based on bardelyne's
// https://windhawk.net/mods/per-monitor-brightness

#include <windhawk_utils.h>
#undef GetCurrentTime
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <atomic>
#include <cwchar>
#include <vector>

namespace xaml = winrt::Windows::UI::Xaml;
namespace controls = winrt::Windows::UI::Xaml::Controls;
namespace {
constexpr wchar_t GridName[] = L"L1Grid";
constexpr wchar_t TileName[] = L"OpenDropQuickSettingsPrototype";
std::atomic_bool hookRegistered{false};
std::atomic_bool missingGridLogged{false};
std::atomic_bool navigationLogged{false};
using Focus = int(WINAPI*)(void*, void*);
Focus originalFocus;
using Navigate = int(WINAPI*)(void*, int, int);
Navigate originalNavigate;
using Connect = int(WINAPI*)(void*, int, void*);
Connect originalConnect;
decltype(&LoadLibraryExW) originalLoadLibrary;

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

void AddOpenDropLink(const controls::Grid& grid) {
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
    controls::HyperlinkButton link;
    link.Content(winrt::box_value(winrt::hstring{L"OpenDrop  ·  Sichtbarkeit"}));
    link.NavigateUri(winrt::Windows::Foundation::Uri{L"opendrop-quick:toggle"});
    link.MinHeight(44);
    link.MinWidth(150);
    controls::Border tile;
    tile.Name(TileName);
    tile.Background(xaml::Media::SolidColorBrush{winrt::Windows::UI::Color{255, 54, 43, 73}});
    tile.CornerRadius(xaml::CornerRadius{8, 8, 8, 8});
    tile.Margin(xaml::Thickness{24, 4, 12, 8});
    tile.HorizontalAlignment(xaml::HorizontalAlignment::Left);
    tile.Child(link);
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

    rows.InsertAt(TileRow, row);
    try {
        for (const auto& [element, index, span] : placements) {
            if (index >= TileRow) controls::Grid::SetRow(element, index + 1);
            else if (index + span > TileRow) controls::Grid::SetRowSpan(element, span + 1);
        }
        children.Append(tile);
    } catch (...) {
        for (const auto& [element, index, span] : placements) {
            controls::Grid::SetRow(element, index);
            controls::Grid::SetRowSpan(element, span);
        }
        rows.RemoveAt(TileRow);
        throw;
    }
    Wh_Log(L"OpenDrop: link added to L1Grid");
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
        if (auto grid = FindGrid(view, 8)) AddOpenDropLink(grid);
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
            AddOpenDropLink(grid);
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
