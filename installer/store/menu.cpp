// The right-click menu of the Store version. A Store package cannot write the registry keys the MSI uses, so Windows asks
// this small DLL (in its own helper process, not inside Explorer) for the two commands. It only starts DubDeck.exe with the paths.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shobjidl.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <new>

// The same ids are in AppxManifest.xml.
static const CLSID kFrom = {0x8d0b7a51, 0x3c1e, 0x4c55, {0x9a, 0x0e, 0x51, 0x7f, 0x2b, 0x6d, 0x40, 0x11}};
static const CLSID kTo   = {0x8d0b7a52, 0x3c1e, 0x4c55, {0x9a, 0x0e, 0x51, 0x7f, 0x2b, 0x6d, 0x40, 0x11}};
static HMODULE g_dll;
static LONG g_live;

static bool ExePath(wchar_t (&exe)[MAX_PATH * 2]) {
    DWORD n = GetModuleFileNameW(g_dll, exe, ARRAYSIZE(exe));
    if (!n || n >= ARRAYSIZE(exe) - 16) return false;
    wchar_t* cut = wcsrchr(exe, L'\\');
    if (!cut) return false;
    lstrcpyW(cut + 1, L"DubDeck.exe");
    return true;
}

// One command line holds 32,767 characters. Longer selections start the program again; it collects the paths of all of them.
class Runner {
    static const int Max = 32000;
    wchar_t exe[MAX_PATH * 2];
    wchar_t* line; int start = 0, at = 0; bool ok;
    void Text(const wchar_t* s) { int n = lstrlenW(s); CopyMemory(line + at, s, n * sizeof(wchar_t)); at += n; line[at] = 0; }
public:
    explicit Runner(bool to) : line(new (std::nothrow) wchar_t[Max + 8]) {
        ok = line && ExePath(exe);
        if (!ok) return;
        line[0] = 0; Text(L"\""); Text(exe); Text(L"\" "); Text(to ? L"--to" : L"--copy"); start = at;
    }
    ~Runner() { delete[] line; }
    HRESULT Add(const wchar_t* path) {
        if (!ok) return E_FAIL;
        int n = lstrlenW(path);
        if (start + n + 5 > Max) return HRESULT_FROM_WIN32(ERROR_FILENAME_EXCED_RANGE);
        if (at + n + 5 > Max) { HRESULT hr = Go(); if (FAILED(hr)) return hr; }
        Text(L" \""); Text(path);
        if (n && path[n - 1] == L'\\') Text(L"\\"); // "D:\" would swallow the closing quote
        Text(L"\"");
        return S_OK;
    }
    HRESULT Go() {
        if (!ok) return E_FAIL;
        if (at == start) return S_OK;
        STARTUPINFOW si = {}; si.cb = sizeof si; PROCESS_INFORMATION pi = {};
        BOOL started = CreateProcessW(exe, line, nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi);
        DWORD error = started ? 0 : GetLastError();
        at = start; line[at] = 0;
        if (!started) return HRESULT_FROM_WIN32(error);
        AllowSetForegroundWindow(pi.dwProcessId);
        CloseHandle(pi.hThread); CloseHandle(pi.hProcess);
        return S_OK;
    }
};

class Command final : public IExplorerCommand, public IObjectWithSite {
    LONG refs = 1; bool to; IUnknown* site = nullptr;
    ~Command() { if (site) site->Release(); InterlockedDecrement(&g_live); }
    // Right-click on the empty part of a folder: some Windows versions pass no items, then the window knows its folder.
    HRESULT Folder(IShellItem** out) {
        IServiceProvider* sp = nullptr; IFolderView* view = nullptr;
        HRESULT hr = site ? site->QueryInterface(IID_PPV_ARGS(&sp)) : E_FAIL;
        if (SUCCEEDED(hr)) { hr = sp->QueryService(SID_SFolderView, IID_PPV_ARGS(&view)); sp->Release(); }
        if (SUCCEEDED(hr)) { hr = view->GetFolder(IID_PPV_ARGS(out)); view->Release(); }
        return hr;
    }
public:
    explicit Command(bool t) : to(t) { InterlockedIncrement(&g_live); }
    IFACEMETHODIMP QueryInterface(REFIID id, void** out) override {
        if (!out) return E_POINTER;
        if (id == IID_IUnknown || id == __uuidof(IExplorerCommand)) *out = static_cast<IExplorerCommand*>(this);
        else if (id == IID_IObjectWithSite) *out = static_cast<IObjectWithSite*>(this);
        else { *out = nullptr; return E_NOINTERFACE; }
        AddRef(); return S_OK;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&refs); }
    IFACEMETHODIMP_(ULONG) Release() override { LONG n = InterlockedDecrement(&refs); if (!n) delete this; return n; }

    IFACEMETHODIMP GetTitle(IShellItemArray*, LPWSTR* s) override { return SHStrDupW(to ? L"Copy to here with DubDeck" : L"Copy with DubDeck", s); }
    IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* s) override { *s = nullptr; wchar_t exe[MAX_PATH * 2]; return ExePath(exe) ? SHStrDupW(exe, s) : E_FAIL; }
    IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* s) override { *s = nullptr; return E_NOTIMPL; }
    IFACEMETHODIMP GetCanonicalName(GUID* g) override { *g = to ? kTo : kFrom; return S_OK; }
    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* f) override { *f = ECF_DEFAULT; return S_OK; }
    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** e) override { *e = nullptr; return E_NOTIMPL; }
    IFACEMETHODIMP GetState(IShellItemArray* items, BOOL, EXPCMDSTATE* state) override {
        DWORD n = 0;
        // only one place to copy to
        *state = to && items && SUCCEEDED(items->GetCount(&n)) && n > 1 ? ECS_HIDDEN : ECS_ENABLED;
        return S_OK;
    }
    IFACEMETHODIMP Invoke(IShellItemArray* items, IBindCtx*) override {
        Runner run(to); DWORD n = 0; HRESULT hr = S_OK;
        auto add = [&](IShellItem* item) {
            LPWSTR path = nullptr;
            if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path))) { HRESULT h = run.Add(path); CoTaskMemFree(path); return h; }
            return S_OK; // not a file or folder on disk
        };
        if (items) items->GetCount(&n);
        if (!n) { IShellItem* here = nullptr; hr = Folder(&here); if (SUCCEEDED(hr)) { hr = add(here); here->Release(); } }
        for (DWORD i = 0; i < n && SUCCEEDED(hr); i++) { IShellItem* item = nullptr; if (SUCCEEDED(items->GetItemAt(i, &item))) { hr = add(item); item->Release(); } }
        return SUCCEEDED(hr) ? run.Go() : hr;
    }
    IFACEMETHODIMP SetSite(IUnknown* s) override { if (s) s->AddRef(); if (site) site->Release(); site = s; return S_OK; }
    IFACEMETHODIMP GetSite(REFIID id, void** out) override { *out = nullptr; return site ? site->QueryInterface(id, out) : E_FAIL; }
};

class Factory final : public IClassFactory {
    LONG refs = 1; bool to;
    ~Factory() { InterlockedDecrement(&g_live); }
public:
    explicit Factory(bool t) : to(t) { InterlockedIncrement(&g_live); }
    IFACEMETHODIMP QueryInterface(REFIID id, void** out) override {
        if (!out) return E_POINTER;
        if (id != IID_IUnknown && id != IID_IClassFactory) { *out = nullptr; return E_NOINTERFACE; }
        *out = static_cast<IClassFactory*>(this); AddRef(); return S_OK;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&refs); }
    IFACEMETHODIMP_(ULONG) Release() override { LONG n = InterlockedDecrement(&refs); if (!n) delete this; return n; }
    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID id, void** out) override {
        *out = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        auto c = new (std::nothrow) Command(to);
        if (!c) return E_OUTOFMEMORY;
        HRESULT hr = c->QueryInterface(id, out); c->Release(); return hr;
    }
    IFACEMETHODIMP LockServer(BOOL on) override { on ? InterlockedIncrement(&g_live) : InterlockedDecrement(&g_live); return S_OK; }
};

extern "C" __declspec(dllexport) HRESULT STDAPICALLTYPE DllGetClassObject(REFCLSID cls, REFIID id, void** out) {
    *out = nullptr;
    if (cls != kFrom && cls != kTo) return CLASS_E_CLASSNOTAVAILABLE;
    auto f = new (std::nothrow) Factory(cls == kTo);
    if (!f) return E_OUTOFMEMORY;
    HRESULT hr = f->QueryInterface(id, out); f->Release(); return hr;
}
extern "C" __declspec(dllexport) HRESULT STDAPICALLTYPE DllCanUnloadNow() { return g_live ? S_FALSE : S_OK; }
BOOL WINAPI DllMain(HINSTANCE dll, DWORD why, void*) { if (why == DLL_PROCESS_ATTACH) { g_dll = dll; DisableThreadLibraryCalls(dll); } return TRUE; }
