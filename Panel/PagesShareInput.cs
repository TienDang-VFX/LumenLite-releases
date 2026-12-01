using System.Collections.Generic;
using System;
using System.Windows;
using System.Windows.Controls;

namespace LumenLite.Panel;

/// <summary>Settings for one mouse and keyboard shared with another LumenLite machine.</summary>
internal sealed class ShareInputPage : Page
{
    private readonly TextBlock _status = Ui.Note("");
    public override string Title => "Chuột & bàn phím chung";

    public ShareInputPage(PanelWindow host) : base(host)
    {
        var s = Store.S;
        var peer = Box(s.ShareInputPeer, "Máy kia (tên hoặc địa chỉ IP)");
        var port = Box(s.ShareInputPort.ToString(), "Cổng");
        var key = new PasswordBox
        {
            Background = Ui.M.Inset, Foreground = Ui.M.Text, CaretBrush = Ui.M.Text, BorderThickness = new Thickness(0),
            Padding = new Thickness(10), FontSize = 13,
        };
        System.Windows.Automation.AutomationProperties.SetName(key, "Mã ghép");
        var edge = s.ShareInputEdge;
        var edges = new[] { ("Left", "Bên trái"), ("Right", "Bên phải"), ("Top", "Phía trên"), ("Bottom", "Phía dưới") };
        string Label(string e) => Array.Find(edges, x => x.Item1.Equals(e, StringComparison.OrdinalIgnoreCase)).Item2 ?? e;
        var edgeHost = new ContentControl { Focusable = false };
        // Where the other machine sits applies at once: pick, then push the pointer there to try it.
        void DrawEdge() => edgeHost.Content = Ui.Choice(Label(edge), Array.ConvertAll(edges, x => (x.Item2, (Action)(() =>
        {
            edge = x.Item1;
            Store.S.ShareInputEdge = edge;
            Store.SaveSoon();
            ShareInput.Restart();
            DrawEdge();
        }))));
        DrawEdge();
        var screenHost = new ContentControl { Focusable = false };
        void DrawScreen()
        {
            var screens = ShareInput.Screens();
            var options = new List<(string, Action)> { (ScreenLabel("", screens), () => PickScreen("")) };
            foreach (var screen in screens)
                options.Add((ScreenLabel(screen.Device, screens), () => PickScreen(screen.Device)));
            screenHost.Content = Ui.Choice(ScreenLabel(Store.S.ShareInputScreen, screens), options, maxWidth: 230);
        }
        void PickScreen(string device)
        {
            Store.S.ShareInputScreen = device;
            Store.SaveSoon();
            ShareInput.Restart();
            DrawScreen();
        }
        DrawScreen();
        var listen = s.ShareInputListen;

        Add(Ui.Group("Chuột & bàn phím chung",
                Ui.Row(null, "Dùng chung với máy khác", "Đưa chuột ra mép màn hình là sang máy kia; Ctrl+Alt+Home luôn đưa về máy này.",
                    Ui.Switch(s.ShareInputEnabled, on => { Store.S.ShareInputEnabled = on; Store.SaveSoon(); ShareInput.Restart(); })),
                Ui.Row(null, "Đặt bằng cách đẩy chuột", "Bấm, rồi trong 20 giây đẩy chuột vào mép màn hình phía có máy kia. Máy kia tự đặt phía ngược lại.",
                    Ui.Action("Đặt", () => ShareInput.Learn(), glyph: "")),
                Ui.Row(null, "Máy kia nằm cạnh màn", "Chỉ mép của màn này dẫn sang máy kia; mép giáp màn khác của máy này không tính.", screenHost),
                Ui.Row(null, "Ở phía", "Ví dụ máy kia đặt trên màn phụ: chọn màn phụ, phía trên. Máy kia chọn phía ngược lại.", edgeHost),
                Ui.Row(null, "Nhận kết nối từ máy kia", $"Mở cổng trên máy này; chỉ cần một trong hai máy bật.",
                    Ui.Switch(listen, on => listen = on)),
                _status)
            .Hint("Cùng mạng LAN. Mọi thao tác đi qua kết nối mã hóa AES-GCM bằng mã ghép; máy dùng mã khác bị từ chối. " +
                  "Windows không cho gõ vào màn hình UAC, màn hình khóa và ứng dụng chạy quyền Administrator trên máy được điều khiển."));
        // What to type on the other machine: this machine's name and addresses, and the pairing key.
        var addresses = ShareInput.Addresses();
        var here = Environment.MachineName + (addresses.Count > 0 ? " · " + string.Join(", ", addresses) : "");
        void Copy(string text, string done)
        {
            try { Clipboard.SetText(text); Host.Toast(done); }
            catch (System.Runtime.InteropServices.ExternalException) { Host.Toast("Không chép được, thử lại."); }
        }
        Add(Ui.Group("Máy này",
                Ui.Row(null, here, "Điền một trong các địa chỉ này (địa chỉ đầu là mạng LAN) vào ô \"Máy kia\" trên máy còn lại.",
                    Ui.Action("Chép IP", () => Copy(addresses.Count > 0 ? addresses[0] : Environment.MachineName,
                        "Đã chép " + (addresses.Count > 0 ? addresses[0] : Environment.MachineName) + "."), glyph: ""))));
        Add(Ui.Group("Kết nối", peer, port, key,
                Ui.Bar(
                    Ui.Action("Tạo mã ngẫu nhiên", () =>
                    {
                        var fresh = ShareInputCipher.NewKey();
                        key.Password = fresh;
                        Copy(fresh, "Đã tạo và chép mã ghép. Dán vào máy kia, rồi bấm \"Lưu và kết nối lại\" trên cả hai máy.");
                    }, glyph: ""),
                    Ui.Action("Chép mã ghép", () =>
                    {
                        var current = key.Password.Trim().Length > 0 ? key.Password.Trim() : ShareInput.SavedKey();
                        if (string.IsNullOrEmpty(current)) Host.Toast("Chưa có mã ghép. Bấm \"Tạo mã ngẫu nhiên\" trước.");
                        else Copy(current, "Đã chép mã ghép. Dán vào ô mã ghép trên máy kia.");
                    }, glyph: "")),
                Ui.Bar(Ui.Action("Lưu và kết nối lại", () =>
                {
                    if (!int.TryParse(port.Text.Trim(), out var p) || p is < 1024 or > 65535)
                    {
                        Host.Toast("Cổng phải là số từ 1024 đến 65535.");
                        return;
                    }
                    if (key.Password.Length > 0 && key.Password.Trim().Length < 12)
                    {
                        Host.Toast("Mã ghép cần ít nhất 12 ký tự, giống nhau trên cả hai máy.");
                        return;
                    }
                    var st = Store.S;
                    st.ShareInputPeer = peer.Text.Trim();
                    st.ShareInputPort = p;
                    st.ShareInputEdge = edge;
                    st.ShareInputListen = listen;
                    if (key.Password.Length > 0) st.ShareInputKey = ShareInput.Protect(key.Password);
                    key.Clear();
                    Store.SaveSoon();
                    ShareInput.Restart();
                    Host.Toast("Đã lưu.");
                })))
            .Hint("Để trống mã ghép nếu không đổi. Máy kia nhập cùng mã ghép, chọn mép ngược lại, và điền tên hoặc IP máy này nếu máy này nhận kết nối."));
        WhileShown(() => ShareInput.Changed += Draw, () => ShareInput.Changed -= Draw);
        // Learning here or on the other machine changes the screen and side: show what they are now.
        Action relayout = () => { edge = Store.S.ShareInputEdge; DrawEdge(); DrawScreen(); };
        WhileShown(() => ShareInput.LayoutChanged += relayout, () => ShareInput.LayoutChanged -= relayout);
        Draw();
    }

    private static TextBox Box(string text, string name)
    {
        var m = Ui.M;
        var box = new TextBox
        {
            Text = text, Background = m.Inset, Foreground = m.Text, CaretBrush = m.Text, BorderThickness = new Thickness(0),
            Padding = new Thickness(10), FontSize = 13, FontFamily = Theme.Font, Margin = new Thickness(0, 0, 0, 6),
        };
        System.Windows.Automation.AutomationProperties.SetName(box, name);
        return box;
    }

    private void Draw() => _status.Text = "Trạng thái: " + ShareInput.Status;

    /// <summary>A screen by where it is and its size ("Màn phụ bên phải · 2560×1440"); empty means every screen.</summary>
    private static string ScreenLabel(string device, List<(string Device, ShareInput.Native.Bounds Area, bool Primary)> screens)
    {
        if (device.Length == 0) return "Cả màn hình (mọi màn)";
        var found = screens.FindIndex(x => x.Device.Equals(device, StringComparison.OrdinalIgnoreCase));
        if (found < 0) return "Màn đã chọn không còn cắm";
        var (_, a, primary) = screens[found];
        if (primary) return $"Màn chính · {a.Width}×{a.Height}";
        var main = screens.Find(x => x.Primary).Area;
        var where = a.Left >= main.Right ? "bên phải" : a.Right <= main.Left ? "bên trái" : a.Bottom <= main.Top ? "phía trên" : a.Top >= main.Bottom ? "phía dưới" : "";
        return $"Màn phụ {where} · {a.Width}×{a.Height}".Replace("  ", " ");
    }
}
