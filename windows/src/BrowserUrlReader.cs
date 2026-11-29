using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace FocusGuard
{
    /// <summary>
    /// Windows の UI Automation（画面読み上げ用の仕組み）で、ブラウザのアドレスバーの URL を読む。
    /// Chrome / Edge / Brave / Firefox のアドレスバーは、ウィンドウの中で最初に見つかる入力欄。
    /// </summary>
    public static class BrowserUrlReader
    {
        /// <summary>アドレスバーを読めるブラウザ（プロセス名）</summary>
        public static readonly string[] SupportedBrowsers = { "chrome", "msedge", "brave", "firefox" };

        public enum ReadResult { Url, NewTab, Editing, Unreadable, Pending }

        /// <summary>1回分の読み取り結果（裏のスレッドで作る）</summary>
        private class Snapshot
        {
            public bool Found;      // アドレスバーが見つかって値を読めた
            public bool Focused;    // アドレスバーに入力中
            public string Value;
        }

        private class Cache
        {
            public AutomationElement Edit;
            public DateTime EditingSince = DateTime.MinValue;
            public Task<Snapshot> Running;
            public DateTime RunningSince;
            public Snapshot Last;
            public DateTime BadSince = DateTime.MinValue;
        }

        private static readonly Dictionary<IntPtr, Cache> CacheByWindow = new Dictionary<IntPtr, Cache>();
        /// <summary>アドレスバーの入力中として止めずにおく最長時間</summary>
        private static readonly TimeSpan MaxEditing = TimeSpan.FromSeconds(20);
        /// <summary>1回の読み取りがこれより長くかかったら「読めない」とみなす</summary>
        private static readonly TimeSpan SlowRead = TimeSpan.FromSeconds(8);
        /// <summary>読み取りが固まったときに、あきらめてやり直すまでの時間</summary>
        private static readonly TimeSpan StuckRead = TimeSpan.FromSeconds(20);

        public static bool IsSupported(string processName)
        {
            return Array.IndexOf(SupportedBrowsers, (processName ?? "").ToLowerInvariant()) >= 0;
        }

        /// <summary>
        /// ウィンドウのアドレスバーを読む。読めたら host に「example.com」の形で入る。
        /// 読み取りは裏のスレッドで行い、画面（タイマー）は待たせない。
        /// まだ読み終わっていないときは Pending（止めも許しもしない）。
        /// badSeconds は「読めない」状態が続いている秒数（呼び出し側はこれが長いときだけ止める）。
        /// </summary>
        public static ReadResult Read(IntPtr hwnd, out string host, out double badSeconds)
        {
            host = null;
            badSeconds = 0;
            if (hwnd == IntPtr.Zero) return ReadResult.Unreadable;

            Cache cache;
            if (!CacheByWindow.TryGetValue(hwnd, out cache))
            {
                cache = new Cache();
                CacheByWindow[hwnd] = cache;
            }

            DateTime now = DateTime.Now;
            if (cache.Running != null && !cache.Running.IsCompleted && now - cache.RunningSince > StuckRead)
            {
                // 固まった読み取りは捨てて、アドレスバーを探し直す
                cache.Running = null;
                cache.Edit = null;
            }
            if (cache.Running == null)
            {
                cache.RunningSince = now;
                cache.Running = StartRead(hwnd, cache);
            }
            // 見つけたアドレスバーを読み直すだけなら一瞬で終わるので、少しだけ待つ
            try { cache.Running.Wait(300); } catch { }

            bool slow = false;
            if (cache.Running.IsCompleted)
            {
                cache.Last = cache.Running.Status == TaskStatus.RanToCompletion ? cache.Running.Result : null;
                if (cache.Last == null) cache.Last = new Snapshot();
                cache.Running = null;
            }
            else if (now - cache.RunningSince > SlowRead)
            {
                slow = true;
            }

            ReadResult r;
            if (slow) r = ReadResult.Unreadable;
            else if (cache.Last == null) r = ReadResult.Pending;   // 最初の読み取りがまだ終わっていない
            else r = Interpret(cache, cache.Last, out host);

            if (r == ReadResult.Unreadable)
            {
                if (cache.BadSince == DateTime.MinValue) cache.BadSince = now;
                badSeconds = (now - cache.BadSince).TotalSeconds;
            }
            else if (r != ReadResult.Pending)
            {
                cache.BadSince = DateTime.MinValue;
            }
            return r;
        }

        private static Task<Snapshot> StartRead(IntPtr hwnd, Cache cache)
        {
            return Task.Factory.StartNew(() =>
            {
                var snap = new Snapshot();
                try
                {
                    AutomationElement edit = cache.Edit;
                    bool focused = false;
                    if (edit != null)
                    {
                        try { focused = edit.Current.HasKeyboardFocus; }
                        catch { edit = null; }
                    }
                    if (edit == null)
                    {
                        edit = FindAddressBar(AutomationElement.FromHandle(hwnd));
                        if (edit == null) return snap;
                        cache.Edit = edit;
                        focused = edit.Current.HasKeyboardFocus;
                    }
                    var vp = (ValuePattern)edit.GetCurrentPattern(ValuePattern.Pattern);
                    snap.Value = vp.Current.Value;
                    snap.Focused = focused;
                    snap.Found = true;
                }
                catch
                {
                    cache.Edit = null;
                }
                return snap;
            }, TaskCreationOptions.LongRunning);
        }

        /// <summary>
        /// アドレスバー（値を持つ入力欄）を、ウィンドウの上の方から順に探す。
        /// ページの中身（Document）の中には入らない。開いているページが大きいと、
        /// 中身まで全部探すのに何秒もかかり、「読めない」と判定されてブラウザごと閉じていたため。
        /// </summary>
        private static AutomationElement FindAddressBar(AutomationElement root)
        {
            if (root == null) return null;
            var walker = TreeWalker.ControlViewWalker;
            int visited = 0;
            return FindEdit(walker, root, 0, ref visited);
        }

        /// <summary>画面の並び順（上から）に探す。FindFirst と同じ順番だが、ページの中身は飛ばす</summary>
        private static AutomationElement FindEdit(TreeWalker walker, AutomationElement parent, int depth, ref int visited)
        {
            if (depth > 25) return null;
            AutomationElement child;
            try { child = walker.GetFirstChild(parent); }
            catch { return null; }
            while (child != null && visited < 1500)
            {
                visited++;
                ControlType type = null;
                try { type = child.Current.ControlType; } catch { }
                if (type == ControlType.Edit)
                {
                    object pat;
                    try
                    {
                        if (child.TryGetCurrentPattern(ValuePattern.Pattern, out pat)) return child;
                    }
                    catch { }
                }
                else if (type != ControlType.Document)
                {
                    var found = FindEdit(walker, child, depth + 1, ref visited);
                    if (found != null) return found;
                }
                try { child = walker.GetNextSibling(child); }
                catch { child = null; }
            }
            return null;
        }

        private static ReadResult Interpret(Cache cache, Snapshot snap, out string host)
        {
            host = null;
            if (!snap.Found) return ReadResult.Unreadable;

            if (snap.Focused)
            {
                if (cache.EditingSince == DateTime.MinValue) cache.EditingSince = DateTime.Now;
                if (DateTime.Now - cache.EditingSince < MaxEditing) return ReadResult.Editing;
            }
            else
            {
                cache.EditingSince = DateTime.MinValue;
            }

            string v = (snap.Value ?? "").Trim();
            if (v.Length == 0) return ReadResult.NewTab;
            if (v.IndexOf(' ') >= 0) return snap.Focused ? ReadResult.Editing : ReadResult.Unreadable;
            string lower = v.ToLowerInvariant();
            if (lower.StartsWith("chrome://newtab") || lower.StartsWith("edge://newtab") || lower.StartsWith("about:newtab")
                || lower.StartsWith("about:home") || lower.StartsWith("brave://newtab") || lower == "about:blank")
                return ReadResult.NewTab;
            host = SiteAllowlist.NormalizeSite(v);
            return host == null ? ReadResult.Unreadable : ReadResult.Url;
        }

        /// <summary>閉じたウィンドウの記録を捨てる</summary>
        public static void Forget(IEnumerable<IntPtr> liveWindows)
        {
            var live = new HashSet<IntPtr>(liveWindows);
            var dead = new List<IntPtr>();
            foreach (var k in CacheByWindow.Keys) if (!live.Contains(k)) dead.Add(k);
            foreach (var k in dead) CacheByWindow.Remove(k);
        }

        // ---- ウィンドウ操作 ----

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        /// <summary>対応ブラウザの、見えているウィンドウをすべて集める（プロセス名つき）</summary>
        public static List<KeyValuePair<IntPtr, string>> VisibleBrowserWindows(ICollection<string> targetNames)
        {
            var pidToName = new Dictionary<uint, string>();
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string n = p.ProcessName.ToLowerInvariant();
                    if (IsSupported(n) && targetNames.Contains(n)) pidToName[(uint)p.Id] = n;
                }
                catch { }
            }
            var result = new List<KeyValuePair<IntPtr, string>>();
            if (pidToName.Count == 0) return result;
            EnumWindows((h, l) =>
            {
                if (!IsWindowVisible(h) || IsIconic(h) || GetWindowTextLength(h) == 0) return true;
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                string name;
                if (pidToName.TryGetValue(pid, out name)) result.Add(new KeyValuePair<IntPtr, string>(h, name));
                return true;
            }, IntPtr.Zero);
            return result;
        }

        /// <summary>開いているタブを閉じる（Ctrl+W）。前面にできないウィンドウは最小化する</summary>
        public static void CloseCurrentTab(IntPtr hwnd)
        {
            try
            {
                if (GetForegroundWindow() != hwnd) SetForegroundWindow(hwnd);
                if (GetForegroundWindow() == hwnd)
                    System.Windows.Forms.SendKeys.SendWait("^w");
                else
                {
                    ShowWindow(hwnd, 6); // SW_MINIMIZE
                }
            }
            catch { }
        }

        /// <summary>そのウィンドウだけを閉じる（ほかのウィンドウと、許可したサイトは残る）</summary>
        public static void CloseWindow(IntPtr hwnd)
        {
            try { PostMessage(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero); } catch { }
        }
    }
}
