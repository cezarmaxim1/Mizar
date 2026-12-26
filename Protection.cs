using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;

namespace Mizar;

/// <summary>
/// Third-party cookies stay blocked everywhere except the ones that belong to Google and YouTube:
/// with those blocked too, Google signed the owner out almost daily (STATUS.md). WebView2 has no API
/// for it, so the exception is written as an ordinary cookie site setting in the profile's
/// Preferences file while the engine is not running. The blocking flag honours it (verified
/// 2026-12-26 with --securitytest). Google's ad and analytics domains are left out on purpose.
/// </summary>
static class CookieExceptions
{
    static readonly string[] Sites =
    {
        "google.com", "google.ro", "youtube.com", "youtube-nocookie.com",
        "googleusercontent.com", "googleapis.com", "withgoogle.com"
    };

    /// <summary>Call before the engine starts. Returns a short status for diag.log.</summary>
    public static string Apply()
    {
        try
        {
            var root = Path.Combine(AppPaths.WebData, "EBWebView");
            var file = Path.Combine(root, "Default", "Preferences");
            var prefs = File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject : new JsonObject();
            if (prefs == null) return "unreadable preferences";

            var node = prefs;
            foreach (var key in new[] { "profile", "content_settings", "exceptions", "cookies" })
            {
                if (node[key] is not JsonObject child) node[key] = child = new JsonObject();
                node = child;
            }
            int added = 0;
            foreach (var site in Sites)
            {
                var pattern = $"[*.]{site},*"; // cookie's site, any top-level page
                if (node[pattern] is JsonObject o && o["setting"]?.GetValue<int>() == 1) continue;
                node[pattern] = new JsonObject { ["setting"] = 1 }; // 1 = allow
                added++;
            }
            if (added == 0) return "present";
            if (EngineRunning(root)) return "engine still running, not written"; // it would overwrite the file

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + ".mizar.tmp";
            File.WriteAllText(tmp, prefs.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            File.Move(tmp, file, true);
            return $"added {added}";
        }
        catch (Exception ex) { ErrorLog.Write("CookieExceptions", ex); return "failed"; }
    }

    /// <summary>The engine keeps "lockfile" open, unshared, while it uses the profile.</summary>
    static bool EngineRunning(string root)
    {
        var path = Path.Combine(root, "lockfile");
        if (!File.Exists(path)) return false;
        try { using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); return false; }
        catch { return true; }
    }
}

/// <summary>Pop-up blocking, shortcut messages from pages, and the site permission list.</summary>
public partial class MainForm
{
    // ---------- Shortcuts pressed inside a page ----------

    /// <summary>
    /// Proves that a shortcut message comes from Mizar's own script: any page may call postMessage.
    /// The script never hands it to page code (see ShortcutScript).
    /// </summary>
    static readonly string ShortcutToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    // ---------- Pop-ups ----------

    readonly TextChip popupChip = new();

    /// <summary>WebView2 has the engine's pop-up blocker off: windows not opened by a click or key are refused here.</summary>
    bool BlockPopup(BrowserTab tab, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (e.IsUserInitiated || settings.PopupSites.Contains(Bookmark.HostOf(tab.Url))) return false;
        e.Handled = true; // no NewWindow: window.open returns null
        tab.PopupsBlocked++;
        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" &&
            tab.BlockedPopups.Count < 10 && !tab.BlockedPopups.Contains(e.Uri)) tab.BlockedPopups.Add(e.Uri);
        if (tab == active) UpdatePopupChip();
        return true;
    }

    void UpdatePopupChip()
    {
        int n = active?.PopupsBlocked ?? 0;
        if (n > 0)
        {
            popupChip.Text = n == 1 ? "Pop-up blocat" : $"Pop-up-uri blocate: {n}";
            tips.SetToolTip(popupChip, "Site-ul a vrut să deschidă o fereastră fără să apeși pe ceva — clic pentru opțiuni");
        }
        if (popupChip.Visible != n > 0) popupChip.Visible = n > 0;
    }

    void ShowPopupMenu()
    {
        if (active is not { } tab) return;
        var host = Bookmark.HostOf(tab.Url);
        var cm = NewMenu();
        foreach (var url in tab.BlockedPopups)
            cm.Items.Add("Deschide " + Trunc(url, 60).Replace("&", "&&"), null, (_, _) => _ = CreateTab(url));
        if (!IsPrivate && host.Length > 0) // a private window leaves no trace in the settings
        {
            if (cm.Items.Count > 0) cm.Items.Add(new ToolStripSeparator());
            cm.Items.Add($"Permite mereu pentru {host}", null, (_, _) =>
            {
                settings.PopupSites.Add(host);
                if (!IsSelfTest) settings.Save();
                tab.ClearPopups();
                UpdatePopupChip();
                tab.Core?.Reload();
            });
        }
        if (cm.Items.Count == 0) return;
        cm.Show(popupChip, new Point(0, popupChip.Height));
    }

    // ---------- Site permissions ----------

    async Task<List<SitePermission>> ListPermissions()
    {
        var list = new List<SitePermission>();
        var cw = tabs.Select(t => t.Core).FirstOrDefault(c => c != null);
        if (cw != null)
        {
            var profile = cw.Profile;
            foreach (var p in await profile.GetNonDefaultPermissionSettingsAsync())
            {
                var (kind, origin) = (p.PermissionKind, p.PermissionOrigin);
                list.Add(new(origin, SitePermission.NameOf(kind), p.PermissionState == CoreWebView2PermissionState.Allow,
                    () => profile.SetPermissionStateAsync(kind, origin, CoreWebView2PermissionState.Default)));
            }
        }
        if (!IsPrivate)
            foreach (var host in settings.PopupSites)
                list.Add(new(host, "pop-up-uri", true, () =>
                {
                    settings.PopupSites.Remove(host);
                    if (!IsSelfTest) settings.Save();
                    return Task.CompletedTask;
                }));
        return list.OrderBy(p => p.Site, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.What).ToList();
    }

    // ---------- Self-test ----------

    /// <summary>
    /// --securitytest, on https://example.com with an empty MIZAR_DATA_DIR: pop-ups, forged shortcuts,
    /// permissions, and which third-party cookies the engine sends.
    /// </summary>
    async Task<string> SecurityTest(CoreWebView2 cw)
    {
        var log = "";
        async Task<string> Eval(string js, bool gesture = false)
        {
            var r = await cw.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                JsonSerializer.Serialize(new { expression = js, userGesture = gesture, awaitPromise = true, returnByValue = true }));
            using var d = JsonDocument.Parse(r);
            return d.RootElement.GetProperty("result").TryGetProperty("value", out var v) ? v.ToString() : "null";
        }
        void Check(string what, bool ok, string more = "") => log += $"security {(ok ? "ok  " : "FAIL")} {what} {more}\n";
        var tab = tabs.First(t => t.Core == cw);

        // forged shortcuts: plain message, old format, synthetic key, and spying on the real message
        int before = tabs.Count;
        await Eval("""
            window.__seen = [];
            const wv = chrome.webview, real = wv.postMessage.bind(wv);
            try { wv.postMessage = m => { __seen.push(String(m)); real(m); }; } catch { }
            Object.prototype.toJSON = function () { __seen.push('json'); return this; };
            real({ mizarKey: 'newtab' }); real('mizarKey:newtab'); real('mizarKey:x:newtab');
            dispatchEvent(new KeyboardEvent('keydown', { ctrlKey: true, key: 't', bubbles: true }));
            1
            """);
        await Task.Delay(1500);
        Check("forged shortcuts ignored", tabs.Count == before, $"tabs {before}->{tabs.Count}");
        foreach (var type in new[] { "keyDown", "keyUp" })
            await cw.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                $"{{\"type\":\"{type}\",\"modifiers\":2,\"key\":\"t\",\"code\":\"KeyT\",\"windowsVirtualKeyCode\":84}}");
        await Task.Delay(1500);
        Check("real Ctrl+T works", tabs.Count == before + 1, $"tabs {before}->{tabs.Count}");
        var seen = await Eval("JSON.stringify(__seen)");
        Check("page can't see the token", !seen.Contains(ShortcutToken));
        Activate(tab);
        await Eval("delete Object.prototype.toJSON; 1");

        // pop-ups
        before = tabs.Count;
        await Task.Delay(6000); // let the key press above stop counting as a user gesture
        await Eval("window.open('https://example.org/'); 1");
        await Task.Delay(1500);
        Check("pop-up without a click blocked", tabs.Count == before && popupChip.Visible, $"chip='{popupChip.Text}'");
        await Eval("window.open('https://example.org/'); 1", gesture: true);
        await Task.Delay(1500);
        Check("pop-up from a click opens", tabs.Count == before + 1);
        Activate(tab);

        // permissions: seen in the list, gone after revoking
        await cw.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Camera, "https://example.com", CoreWebView2PermissionState.Allow);
        settings.PopupSites.Add("example.net");
        var perms = await ListPermissions();
        using (var dlg = new PermissionsDialog(perms))
        {
            dlg.Show(this);
            await Task.Delay(500);
            using var bmp = new Bitmap(dlg.Width, dlg.Height);
            dlg.DrawToBitmap(bmp, new Rectangle(Point.Empty, dlg.Size));
            bmp.Save(startArgs[Array.IndexOf(startArgs, "--selftest") + 2] + ".permissions.png");
        }
        foreach (var p in perms) await p.Revoke();
        Check("permissions listed and revoked", perms.Count == 2 && (await ListPermissions()).Count == 0, $"listed={string.Join("; ", perms)}");

        // third-party cookies: what the engine attached or refused, per host
        string[] hosts = { "www.google.com", "www.youtube.com", "httpbin.org" };
        foreach (var h in hosts)
        {
            var c = cw.CookieManager.CreateCookie("mizartest", "1", h, "/");
            c.IsSecure = true;
            c.SameSite = CoreWebView2CookieSameSiteKind.None;
            cw.CookieManager.AddOrUpdateCookie(c);
        }
        var sent = new Dictionary<string, bool>();
        var urls = new Dictionary<string, string>();
        var extra = cw.GetDevToolsProtocolEventReceiver("Network.requestWillBeSentExtraInfo");
        var request = cw.GetDevToolsProtocolEventReceiver("Network.requestWillBeSent");
        request.DevToolsProtocolEventReceived += (_, e) =>
        {
            using var d = JsonDocument.Parse(e.ParameterObjectAsJson);
            urls[d.RootElement.GetProperty("requestId").GetString()!] = new Uri(d.RootElement.GetProperty("request").GetProperty("url").GetString()!).Host;
        };
        var infos = new List<(string id, bool sent)>();
        extra.DevToolsProtocolEventReceived += (_, e) =>
        {
            using var d = JsonDocument.Parse(e.ParameterObjectAsJson);
            foreach (var a in d.RootElement.GetProperty("associatedCookies").EnumerateArray())
                if (a.GetProperty("cookie").GetProperty("name").GetString() == "mizartest")
                    infos.Add((d.RootElement.GetProperty("requestId").GetString()!, a.GetProperty("blockedReasons").GetArrayLength() == 0));
        };
        await cw.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
        foreach (var h in hosts)
            await Eval($"fetch('https://{h}/robots.txt', {{ mode: 'no-cors', credentials: 'include' }}).then(() => 1, () => 0)");
        await Task.Delay(1000);
        foreach (var (id, ok) in infos) if (urls.TryGetValue(id, out var h)) sent[h] = ok;
        string State(string h) => sent.TryGetValue(h, out var ok) ? ok ? "sent" : "blocked" : "no data";
        bool blocking = settings.BlockThirdPartyCookies;
        Check($"cookies on example.com (blocking {(blocking ? "on" : "off")})",
            State(hosts[0]) == "sent" && State(hosts[1]) == "sent" && State(hosts[2]) == (blocking ? "blocked" : "sent"),
            string.Join(", ", hosts.Select(h => $"{h}={State(h)}")));
        return log;
    }
}

/// <summary>One saved answer to a site's request (camera, location...), and how to forget it.</summary>
public record SitePermission(string Site, string What, bool Allowed, Func<Task> Revoke)
{
    public override string ToString() => $"{Site}  —  {What}: {(Allowed ? "permis" : "blocat")}";

    public static string NameOf(CoreWebView2PermissionKind kind) => kind switch
    {
        CoreWebView2PermissionKind.Camera => "cameră",
        CoreWebView2PermissionKind.Microphone => "microfon",
        CoreWebView2PermissionKind.Geolocation => "locație",
        CoreWebView2PermissionKind.Notifications => "notificări",
        CoreWebView2PermissionKind.ClipboardRead => "citirea clipboardului",
        CoreWebView2PermissionKind.MultipleAutomaticDownloads => "descărcări multiple",
        CoreWebView2PermissionKind.FileReadWrite => "fișiere de pe calculator",
        CoreWebView2PermissionKind.Autoplay => "redare automată",
        CoreWebView2PermissionKind.LocalFonts => "fonturi instalate",
        CoreWebView2PermissionKind.OtherSensors => "senzori",
        CoreWebView2PermissionKind.MidiSystemExclusiveMessages => "dispozitive MIDI",
        CoreWebView2PermissionKind.WindowManagement => "gestionarea ferestrelor",
        _ => kind.ToString()
    };
}

public class PermissionsDialog : Form
{
    public PermissionsDialog(List<SitePermission> items)
    {
        Text = "Permisiunile site-urilor";
        Font = Ui.Font;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;
        ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var col = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Padding = new Padding(18, 12, 18, 14) };
        var info = new Label { AutoSize = true, MaximumSize = new Size(520, 0), Tag = "muted", Margin = new Padding(0, 0, 0, 8) };
        var list = new ListBox { Width = 520, Height = 240, SelectionMode = SelectionMode.MultiExtended, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle };
        foreach (var p in items) list.Items.Add(p);
        list.HandleCreated += (_, _) => Native.SetWindowTheme(list.Handle, Theme.Dark ? "DarkMode_Explorer" : "Explorer", null);

        var revoke = Ui.Btn("Revocă");
        var close = Ui.Btn("Închide");
        close.DialogResult = DialogResult.Cancel;
        void Refresh2()
        {
            revoke.Enabled = list.SelectedItems.Count > 0;
            info.Text = list.Items.Count == 0
                ? "Niciun site nu are permisiuni salvate."
                : "Alege unul sau mai multe rânduri și apasă Revocă. Site-ul va trebui să ceară din nou; o pagină deja deschisă trebuie reîncărcată.";
        }
        list.SelectedIndexChanged += (_, _) => Refresh2();
        revoke.Click += async (_, _) =>
        {
            revoke.Enabled = false;
            foreach (var p in list.SelectedItems.Cast<SitePermission>().ToList())
            {
                try { await p.Revoke(); }
                catch (Exception ex) { ErrorLog.Write("Revoke permission", ex); continue; }
                if (IsDisposed) return;
                list.Items.Remove(p);
            }
            Refresh2();
        };
        Refresh2();

        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 8, 0, 0) };
        buttons.Controls.Add(revoke);
        buttons.Controls.Add(close);
        col.Controls.Add(info);
        col.Controls.Add(list);
        col.Controls.Add(buttons);
        Controls.Add(col);
        CancelButton = close;
        Theme.ApplyToDialog(this);
    }
}
