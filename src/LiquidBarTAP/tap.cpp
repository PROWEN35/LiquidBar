// LiquidBarTAP: a XAML diagnostics "TAP" DLL that Windows loads into explorer.exe
// when LiquidBar calls InitializeXamlDiagnosticsEx. On Windows 11 the taskbar draws
// a solid XAML rectangle over the window's composition backdrop, so accent effects
// (blur / acrylic / transparent) are invisible. This DLL finds that rectangle
// ("BackgroundFill" / "BackgroundStroke" under Taskbar.TaskbarBackground) and fades
// it out. LiquidBar talks to it through a message-only window:
//   WM_APP+1, wParam = 1 -> hide the XAML background, 0 -> restore it.

#include <unknwn.h>
#include <windows.h>
#include <ocidl.h>
#include <inspectable.h>
#include <xamlOM.h>
#undef GetCurrentTime

#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.UI.Core.h>
#include <winrt/Windows.UI.Xaml.h>

#include <cstdio>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

namespace wux = winrt::Windows::UI::Xaml;

// {9A4B2C61-5E0D-4F3B-8C1A-7D2E6F4B3A10}
static constexpr CLSID CLSID_LiquidBarTAP = {
    0x9a4b2c61, 0x5e0d, 0x4f3b, {0x8c, 0x1a, 0x7d, 0x2e, 0x6f, 0x4b, 0x3a, 0x10}};

static constexpr UINT WM_LB_SETHIDDEN = WM_APP + 1;
static constexpr wchar_t kWndClass[] = L"LiquidBarTAPWnd";

static HMODULE g_module = nullptr;
static std::mutex g_lock;
static std::vector<winrt::weak_ref<wux::UIElement>> g_targets;
static std::unordered_map<InstanceHandle, std::pair<InstanceHandle, std::wstring>> g_nodes;
static bool g_hidden = true;
static HWND g_wnd = nullptr;

static void SetOpacitySafe(const wux::UIElement& el, double opacity)
{
    try
    {
        auto dispatcher = el.Dispatcher();
        if (dispatcher && !dispatcher.HasThreadAccess())
        {
            winrt::weak_ref<wux::UIElement> weak = el;
            dispatcher.RunAsync(winrt::Windows::UI::Core::CoreDispatcherPriority::Normal, [weak, opacity]
            {
                try
                {
                    if (auto e = weak.get()) e.Opacity(opacity);
                }
                catch (...) {}
            });
            return;
        }
        el.Opacity(opacity);
    }
    catch (...) {}
}

static void SetHidden(bool hidden)
{
    std::lock_guard guard(g_lock);
    g_hidden = hidden;
    std::vector<winrt::weak_ref<wux::UIElement>> alive;
    for (auto& weak : g_targets)
    {
        if (auto el = weak.get())
        {
            SetOpacitySafe(el, hidden ? 0.0 : 1.0);
            alive.push_back(weak);
        }
    }
    g_targets.swap(alive);
}

static LRESULT CALLBACK TapWndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam)
{
    if (msg == WM_LB_SETHIDDEN)
    {
        SetHidden(wParam != 0);
        return 1;
    }
    return DefWindowProcW(hwnd, msg, wParam, lParam);
}

static void EnsureWindow()
{
    if (g_wnd) return;
    WNDCLASSEXW wc{sizeof(wc)};
    wc.lpfnWndProc = TapWndProc;
    wc.hInstance = g_module;
    wc.lpszClassName = kWndClass;
    RegisterClassExW(&wc);
    g_wnd = CreateWindowExW(0, kWndClass, L"", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, g_module, nullptr);
}

// Caller holds g_lock. Unknown ancestry is accepted so a missed parent
// announcement does not leave the taskbar unfixed.
static bool UnderTaskbarBackground(InstanceHandle parent)
{
    InstanceHandle cur = parent;
    for (int depth = 0; depth < 8 && cur != 0; ++depth)
    {
        auto it = g_nodes.find(cur);
        if (it == g_nodes.end()) return true;
        if (it->second.second.find(L"TaskbarBackground") != std::wstring::npos) return true;
        cur = it->second.first;
    }
    return false;
}

struct Watcher : winrt::implements<Watcher, IVisualTreeServiceCallback2, winrt::non_agile>
{
    winrt::com_ptr<IXamlDiagnostics> m_diag;

    explicit Watcher(winrt::com_ptr<IUnknown> const& site) : m_diag(site.as<IXamlDiagnostics>()) {}

    HRESULT STDMETHODCALLTYPE OnVisualTreeChange(ParentChildRelation relation, VisualElement element,
                                                 VisualMutationType mutationType) noexcept override
    {
        std::wstring type = element.Type ? element.Type : L"";
        std::wstring name = element.Name ? element.Name : L"";
        SysFreeString(element.Type);
        SysFreeString(element.Name);
        SysFreeString(element.SrcInfo.FileName);

        try
        {
            EnsureWindow();
            std::lock_guard guard(g_lock);
            if (mutationType == Add)
            {
                g_nodes[element.Handle] = {relation.Parent, type};
                const bool isTarget = type == L"Windows.UI.Xaml.Shapes.Rectangle" &&
                                      (name == L"BackgroundFill" || name == L"BackgroundStroke") &&
                                      UnderTaskbarBackground(relation.Parent);
                if (isTarget)
                {
                    winrt::Windows::Foundation::IInspectable obj;
                    if (SUCCEEDED(m_diag->GetIInspectableFromHandle(
                            element.Handle, reinterpret_cast<::IInspectable**>(winrt::put_abi(obj)))))
                    {
                        if (auto ui = obj.try_as<wux::UIElement>())
                        {
                            g_targets.emplace_back(ui);
                            if (g_hidden) SetOpacitySafe(ui, 0.0);
                        }
                    }
                }
            }
            else if (mutationType == Remove)
            {
                g_nodes.erase(element.Handle);
            }
        }
        catch (...) {}
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE OnElementStateChanged(InstanceHandle, VisualElementState, LPCWSTR) noexcept override
    {
        return S_OK;
    }
};

static winrt::com_ptr<Watcher> g_watcher;

struct Tap : winrt::implements<Tap, IObjectWithSite, winrt::non_agile>
{
    winrt::com_ptr<IUnknown> m_site;

    HRESULT STDMETHODCALLTYPE SetSite(IUnknown* site) noexcept override
    {
        m_site.copy_from(site);
        if (!site) return S_OK;

        // AdviseVisualTreeChange deadlocks if called on the thread that invoked SetSite.
        winrt::com_ptr<IUnknown> siteCopy = m_site;
        std::thread([siteCopy]
        {
            try
            {
                winrt::init_apartment(winrt::apartment_type::multi_threaded);
                auto service = siteCopy.as<IVisualTreeService3>();
                g_watcher = winrt::make_self<Watcher>(siteCopy);
                service->AdviseVisualTreeChange(g_watcher.get());
            }
            catch (...) {}
        }).detach();
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetSite(REFIID riid, void** ppv) noexcept override
    {
        if (!m_site) { *ppv = nullptr; return E_FAIL; }
        return m_site->QueryInterface(riid, ppv);
    }
};

struct Factory : winrt::implements<Factory, IClassFactory>
{
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID riid, void** ppv) noexcept override
    {
        *ppv = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        try
        {
            return winrt::make_self<Tap>().as<IObjectWithSite>()->QueryInterface(riid, ppv);
        }
        catch (...)
        {
            return winrt::to_hresult();
        }
    }

    HRESULT STDMETHODCALLTYPE LockServer(BOOL) noexcept override { return S_OK; }
};

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv)
{
    *ppv = nullptr;
    if (clsid != CLSID_LiquidBarTAP) return CLASS_E_CLASSNOTAVAILABLE;
    try
    {
        return winrt::make_self<Factory>().as<IClassFactory>()->QueryInterface(riid, ppv);
    }
    catch (...)
    {
        return winrt::to_hresult();
    }
}

// Stay loaded: XAML objects hold callbacks into this module.
STDAPI DllCanUnloadNow() { return S_FALSE; }

// Called from LiquidBar.exe (not from explorer). Asks the XAML runtime inside
// explorer (pid) to load this DLL as a diagnostics TAP.
extern "C" HRESULT WINAPI LiquidBarInject(DWORD pid, LPCWSTR dllPath)
{
    HMODULE xaml = LoadLibraryExW(L"Windows.UI.Xaml.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!xaml) return HRESULT_FROM_WIN32(GetLastError());

    using InitFn = HRESULT(WINAPI*)(LPCWSTR, DWORD, LPCWSTR, LPCWSTR, CLSID, LPCWSTR);
    auto init = reinterpret_cast<InitFn>(GetProcAddress(xaml, "InitializeXamlDiagnosticsEx"));
    if (!init) return HRESULT_FROM_WIN32(ERROR_PROC_NOT_FOUND);

    HRESULT hr = E_FAIL;
    for (int i = 1; i <= 10; ++i)
    {
        wchar_t endpoint[64];
        swprintf_s(endpoint, L"VisualDiagConnection%d", i);
        hr = init(endpoint, pid, nullptr, dllPath, CLSID_LiquidBarTAP, nullptr);
        if (SUCCEEDED(hr)) break;
    }
    return hr;
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = module;
        DisableThreadLibraryCalls(module);
    }
    return TRUE;
}
