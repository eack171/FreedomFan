using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace FanPilot;

/// <summary>
/// Freedom Fan's own app window. Shows the dashboard with Windows' built-in WebView2 engine,
/// so there's no browser tab. Blocks until the window is closed.
/// </summary>
public static class DashboardWindow
{
    static readonly Color Bg = Color.FromArgb(15, 17, 21);

    public static void Run(string url)
    {
        var ui = new Thread(() =>
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var form = new Form
            {
                Text = "Freedom Fan",
                Width = 1320,
                Height = 920,
                MinimumSize = new Size(720, 520),
                StartPosition = FormStartPosition.CenterScreen,
                BackColor = Bg,
            };
            try { form.Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }

            var web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Bg };
            form.Controls.Add(web);

            form.Load += async (_, _) =>
            {
                try
                {
                    var dataDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FreedomFan", "WebView2");
                    var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
                    await web.EnsureCoreWebView2Async(env);

                    var s = web.CoreWebView2.Settings;
                    s.AreDevToolsEnabled = false;
                    s.AreDefaultContextMenusEnabled = false;
                    s.IsStatusBarEnabled = false;
                    s.IsZoomControlEnabled = false;
                    s.AreBrowserAcceleratorKeysEnabled = false;

                    // Keep everything inside the app: never navigate away or open popups.
                    web.CoreWebView2.NewWindowRequested += (_, e) => e.Handled = true;
                    web.CoreWebView2.NavigationStarting += (_, e) =>
                    {
                        if (!e.Uri.StartsWith(url, StringComparison.OrdinalIgnoreCase)) e.Cancel = true;
                    };
                    web.CoreWebView2.DocumentTitleChanged += (_, _) => form.Text = web.CoreWebView2.DocumentTitle;

                    web.Source = new Uri(url);
                }
                catch (Exception ex)
                {
                    // WebView2 runtime missing or broken (rare on Windows 10/11): fall back to the browser.
                    MessageBox.Show(form,
                        "Freedom Fan couldn't open its window (" + ex.Message + ").\n\nThe control panel will open in your browser instead. " +
                        "Installing Microsoft's \"WebView2 Runtime\" fixes this.",
                        "Freedom Fan", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
                    form.Close();
                }
            };

            Application.Run(form);
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
    }

    public static void Message(string text, bool error = false) =>
        MessageBox.Show(text, "Freedom Fan", MessageBoxButtons.OK, error ? MessageBoxIcon.Error : MessageBoxIcon.Information);
}
