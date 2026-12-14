using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using System.Web.Script.Serialization;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace GlowBoard
{
    /// <summary>
    /// Cửa sổ Overview rời: cửa sổ Windows bình thường (phóng to / thu nhỏ / kéo giãn), nằm trên taskbar.
    /// Không tự kết nối Firebase: board chính gửi dữ liệu sang qua host (tin nhắn "ovData").
    /// </summary>
    internal sealed class OverviewForm : Form
    {
        private readonly WebView2 _web;
        private readonly Settings _settings;
        private readonly CoreWebView2Environment _env;
        private readonly Func<string> _lastData;
        private readonly Action<string> _openLink;
        private readonly Action<string> _toBoard;
        private readonly Action _openAttendance;
        private readonly bool _att;      // true = cửa sổ bảng chấm công (Ngày off), false = Overview
        private readonly string _key;    // tiền tố lưu vị trí cửa sổ trong settings
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private bool _ready;
        private Rectangle? _widenBase;   // kích thước trước khi mở bảng ngày off (cửa sổ rộng thêm sang trái)

        public OverviewForm(CoreWebView2Environment env, Settings settings, Icon icon, Func<string> lastData, Action<string> openLink, Action<string> toBoard, Action openAttendance = null, bool attendance = false)
        {
            _env = env; _settings = settings; _lastData = lastData; _openLink = openLink; _toBoard = toBoard;
            _openAttendance = openAttendance; _att = attendance; _key = attendance ? "At" : "Ov";
            Text = attendance ? "Mondiro GlowBoard – Admin" : "Mondiro GlowBoard – Overview";   // không ghi tên bảng: chưa đăng nhập thì không lộ đây là bảng gì
            Icon = icon;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(0x2B, 0x2D, 0x31);
            MinimumSize = new Size(Scale(360), Scale(300));
            Bounds = InitialBounds();
            if (_settings.GetBool(_key + "Max")) WindowState = FormWindowState.Maximized;

            _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0x2B, 0x2D, 0x31) };
            Controls.Add(_web);

            ResizeEnd += (s, e) => SaveBounds();
            FormClosing += (s, e) => SaveBounds();
        }

        private int Scale(int px) => (int)Math.Round(px * DeviceDpi / 96.0);

        private Rectangle InitialBounds()
        {
            var r = new Rectangle(_settings.GetInt(_key + "X", int.MinValue), _settings.GetInt(_key + "Y", int.MinValue),
                                  _settings.GetInt(_key + "W", 0), _settings.GetInt(_key + "H", 0));
            bool visible = r.Width > 0 && r.Height > 0 &&
                           Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(new Rectangle(r.X + 40, r.Y + 10, Math.Max(1, r.Width - 80), Scale(30))));
            if (visible) return r;
            var wa = Screen.PrimaryScreen.WorkingArea;
            int w = Math.Min(Scale(_att ? 1180 : 640), wa.Width - Scale(40)), h = Math.Min(Scale(_att ? 480 : 720), wa.Height - Scale(40));
            return new Rectangle(wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - h) / 2, w, h);
        }

        private void SaveBounds()
        {
            _settings.Set(_key + "Max", WindowState == FormWindowState.Maximized ? 1 : 0);
            if (WindowState == FormWindowState.Normal && _widenBase == null)
            {
                _settings.Set(_key + "X", Left); _settings.Set(_key + "Y", Top); _settings.Set(_key + "W", Width); _settings.Set(_key + "H", Height);
            }
            _settings.Save();
        }

        // Thanh tiêu đề tối cùng màu giao diện (Windows 10 20H1+ / Windows 11)
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int on = 1;
                NativeMethods.DwmSetWindowAttribute(Handle, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
                int caption = 0x0026211F;   // #1F2126 (COLORREF = 0x00BBGGRR)
                NativeMethods.DwmSetWindowAttribute(Handle, NativeMethods.DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
            }
            catch { }
        }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            try { await _web.EnsureCoreWebView2Async(_env); }
            catch { Close(); return; }
            var core = _web.CoreWebView2;
            MainForm.SetupCore(core, _env, _openLink);
            core.WebMessageReceived += OnWebMessage;
            core.Navigate(MainForm.AppOrigin + (_att ? "index.html?att=1" : "index.html?ov=1"));
        }

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            Dictionary<string, object> msg;
            try { msg = _json.Deserialize<Dictionary<string, object>>(e.TryGetWebMessageAsString()); }
            catch { return; }
            string Str(string k) => msg.TryGetValue(k, out var v) ? v as string : null;
            switch (Str("type"))
            {
                case "ovReady":
                    _ready = true;
                    var d = _lastData();
                    if (d != null) PostRaw(d);
                    break;
                case "openLink": _openLink(Str("url")); break;
                case "attOpen": _openAttendance?.Invoke(); break;
                case "closeWin": Close(); break;
                case "ovWiden": Widen(msg.TryGetValue("on", out var on) && on is bool b && b, msg.TryGetValue("add", out var add) ? Convert.ToDouble(add) : 0); break;
                case "ovMeta":
                case "ovRefresh": _toBoard(e.TryGetWebMessageAsString()); break;   // board ghi lên Firebase
            }
        }

        /// <summary>Mở bảng ngày off: rộng thêm sang trái (giữ nguyên chỗ phần Overview); đóng bảng: về kích thước cũ.</summary>
        private void Widen(bool on, double addCss)
        {
            if (WindowState != FormWindowState.Normal) return;
            if (on && _widenBase == null)
            {
                _widenBase = Bounds;
                var wa = Screen.FromHandle(Handle).WorkingArea;
                int add = (int)Math.Round(addCss * DeviceDpi / 96.0);
                int w = Math.Min(wa.Width, Width + add);
                int x = Math.Max(wa.Left, Right - w);
                Bounds = new Rectangle(x, Top, w, Height);
            }
            else if (!on && _widenBase != null)
            {
                int w = _widenBase.Value.Width;
                Bounds = new Rectangle(Right - w, Top, w, Height);
                _widenBase = null;
            }
        }

        /// <summary>Chuyển nguyên tin nhắn "ovData" từ board chính sang trang Overview.</summary>
        public void PostRaw(string json)
        {
            if (!_ready || _web.CoreWebView2 == null) return;
            _web.CoreWebView2.PostWebMessageAsString(json);
        }

        public void BringUp()
        {
            if (WindowState == FormWindowState.Minimized) WindowState = _settings.GetBool(_key + "Max") ? FormWindowState.Maximized : FormWindowState.Normal;
            Show();
            Activate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _web?.Dispose();
            base.Dispose(disposing);
        }
    }
}
