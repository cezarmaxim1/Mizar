using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace Mizar;

/// <summary>
/// Running downloads must not be cut or paused by Mizar (checked with --downloadguard):
/// <list type="bullet">
/// <item>sleeping or closing a tab doesn't stop them, but a disposed view stops reporting, so a closed
/// tab that still downloads is kept hidden and suspended until it is done;</item>
/// <item>a window with a download that closes while other windows are open only hides;</item>
/// <item>closing Mizar itself would cut them, so it asks first;</item>
/// <item>the PC is kept from going to sleep, and connections are not flushed (NetRepair.cs).</item>
/// </list>
/// diag.log says how each one ended and notes long pauses, so a stalled download can be told apart
/// from a server problem.
/// </summary>
public partial class MainForm
{
    sealed class DownloadInfo
    {
        public required CoreWebView2DownloadOperation Op;
        public required MainForm Window;
        public required string Host;
        public BrowserTab? Tab;
        public DateTime Started = DateTime.UtcNow, LastProgress = DateTime.UtcNow;
        public long Bytes;
        public double LongestPause;
    }

    /// <summary>Downloads of all windows that haven't ended (UI thread only). Also keeps the operations referenced.</summary>
    static readonly List<DownloadInfo> downloads = new();

    /// <summary>Closed tabs of this window that are still downloading.</summary>
    readonly List<BrowserTab> parkedTabs = new();

    /// <summary>The window was closed while downloading: it is hidden and closes when they end.</summary>
    bool closeWhenDownloaded;

    /// <summary>A pause in the data longer than this is written to diag.log.</summary>
    const double PauseSeconds = 10;

    static bool Running(DownloadInfo d)
    {
        try { return d.Op.State == CoreWebView2DownloadState.InProgress; }
        catch { return false; }
    }

    static bool Downloading(MainForm? window = null) =>
        downloads.Any(d => (window == null || d.Window == window) && Running(d));

    void TrackDownload(CoreWebView2? source, CoreWebView2DownloadOperation op)
    {
        var d = new DownloadInfo { Op = op, Window = this, Host = DiagHost(op.Uri), Tab = tabs.FirstOrDefault(t => t.Core == source) };
        downloads.Add(d);
        op.BytesReceivedChanged += (_, _) =>
        {
            var now = DateTime.UtcNow;
            var gap = (now - d.LastProgress).TotalSeconds;
            if (d.Bytes > 0 && gap > PauseSeconds) DiagLog.Write($"download {d.Host}: no data for {gap:0} s, going again");
            if (d.Bytes > 0) d.LongestPause = Math.Max(d.LongestPause, gap);
            d.LastProgress = now;
            d.Bytes = op.BytesReceived;
        };
        op.StateChanged += (_, _) => DownloadStateChanged(d);
        KeepAwake();
    }

    static void DownloadStateChanged(DownloadInfo d)
    {
        var state = d.Op.State;
        // paused by the owner: reported as "interrupted", but it can go on, so keep following it
        bool paused = state == CoreWebView2DownloadState.Interrupted &&
                      d.Op.InterruptReason == CoreWebView2DownloadInterruptReason.UserPaused;
        if (state == CoreWebView2DownloadState.InProgress || paused)
        {
            d.LastProgress = DateTime.UtcNow;
            KeepAwake();
            return;
        }
        if (!downloads.Remove(d)) return;
        var now = DateTime.UtcNow;
        var how = state == CoreWebView2DownloadState.Completed ? "completed" : $"interrupted ({d.Op.InterruptReason})";
        DiagLog.Write($"download {d.Host}: {how}, {d.Op.BytesReceived / 1048576.0:0.0} MB in {(now - d.Started).TotalSeconds:0} s, " +
                      $"longest pause {d.LongestPause:0} s, last data {(now - d.LastProgress).TotalSeconds:0} s ago");
        KeepAwake();
        var w = d.Window;
        // later: we are inside an event of the view that may be disposed now
        if (!w.IsDisposed && w.IsHandleCreated) w.BeginInvoke(() => w.AfterDownload(d.Tab));
    }

    void AfterDownload(BrowserTab? tab)
    {
        if (tab != null && parkedTabs.Contains(tab) && !downloads.Any(d => d.Tab == tab))
        {
            parkedTabs.Remove(tab);
            DisposeTab(tab);
        }
        if (closeWhenDownloaded && !Visible && !downloads.Any(d => d.Window == this)) Close();
        Main.CloseIfNothingLeft();
    }

    /// <summary>Main window: no window on screen and nothing downloading means Mizar is done.</summary>
    void CloseIfNothingLeft()
    {
        if (IsDisposed || closingAll || Visible || downloads.Count > 0) return;
        if (extraWindows.Concat(privateWindows).Any(w => !w.IsDisposed && (w.Visible || w.closeWhenDownloaded))) return;
        CloseAll();
    }

    /// <summary>A closed tab that is still downloading: silent, suspended, out of the strip.</summary>
    async void ParkTab(BrowserTab tab)
    {
        parkedTabs.Add(tab);
        tab.View.Visible = false;
        var cw = tab.Core;
        if (cw == null) return;
        try
        {
            cw.IsMuted = true;
            await cw.ExecuteScriptAsync("document.querySelectorAll('video,audio').forEach(m => m.pause())");
            if (!tab.View.IsDisposed) await cw.TrySuspendAsync();
        }
        catch { }
    }

    /// <summary>
    /// The user is closing this window. Returns true if the close must not happen: downloads are
    /// running and either the window only hides, or the owner chose not to quit.
    /// </summary>
    bool HoldForDownloads()
    {
        var main = Main;
        if (main.closingAll || !downloads.Any(Running)) return false;
        bool others = main.extraWindows.Concat(main.privateWindows).Append(main)
            .Any(w => w != this && !w.IsDisposed && w.Visible);
        if (others)
        {
            if (!Downloading(this)) return false;
            BeginInvoke(HideForDownloads);
            return true;
        }
        if (!MayCutDownloads())
        {
            if (tabs.Count == 0) BeginInvoke(async () => await NewTabFocused());
            return true;
        }
        // yes, quit: the hidden windows go too
        main.closingAll = true;
        if (this == main) return false;
        BeginInvoke(main.Close);
        return true;
    }

    void HideForDownloads()
    {
        if (this == Main) { HideMainWindow(); return; }
        closeWhenDownloaded = true;
        HideSuggestions();
        Hide();
        droppingTabs = true;
        try { foreach (var t in tabs.ToList()) CloseTab(t); }
        finally { droppingTabs = false; }
        active = null;
        if (Main.lastUsed == this) Main.lastUsed = null;
        Main.sessionDirty = true;
    }

    /// <summary>Asks before something that would cut the running downloads.</summary>
    bool MayCutDownloads()
    {
        if (!downloads.Any(Running)) return true;
        if (IsSelfTest) return false;
        return MessageBox.Show(Visible ? this : null, "O descărcare e în curs și se va întrerupe dacă închizi Mizar.\n\nÎnchizi oricum?",
            "Mizar", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);

    /// <summary>While something downloads, Windows must not put the PC to sleep on its own (the screen may turn off).</summary>
    static void KeepAwake()
    {
        const uint Continuous = 0x80000000, SystemRequired = 0x00000001;
        SetThreadExecutionState(downloads.Any(Running) ? Continuous | SystemRequired : Continuous);
    }
}
