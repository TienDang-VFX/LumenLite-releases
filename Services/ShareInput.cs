// Shared mouse and keyboard between two LumenLite machines; see ShareInputProtocol.cs for the Mouse Without Borders
// (Microsoft PowerToys, MIT License) credit and license notice.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace LumenLite;

/// <summary>
/// One mouse and keyboard for two machines: move the pointer off the edge of this screen that faces the other
/// machine and both now drive it; move it back off that machine's edge (or press Ctrl+Alt+Home) to come home.
/// While the other machine has the input, low-level hooks here hold every move, click, wheel and key back and send
/// them over an AES-GCM link; the other LumenLite replays them with SendInput. Text on the clipboard follows the
/// pointer. A link that goes quiet for five seconds brings the input home and lets go of every key it pressed.
/// </summary>
internal static class ShareInput
{
    public const int DefaultPort = 15110;
    private static readonly string[] ImportPaths =
    {
        Path.Combine(Store.Folder, "share-input.json"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LumenLite", "share-input.json"),
    };

    private static Dispatcher? _ui;
    private static CancellationTokenSource? _stop;
    private static Link? _link;
    private static byte[]? _key;
    private static readonly Channel<byte[]> Outbox = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });

    // Input state, written by the hook thread and the link reader.
    private static volatile bool _remote;      // this machine's mouse and keyboard drive the other one
    private static volatile bool _controlled;  // the other machine drives this one
    private static ShareInputEdge _myEdge = ShareInputEdge.Right;
    private static ShareInputEdge _entryEdge;
    private static string _screen = "";  // the one screen whose edge leads to the other machine; empty for the whole desktop
    private static Native.POINT _park;
    private static bool _ctrl, _alt;
    private static readonly HashSet<(ushort Vk, ushort Scan, bool Ext)> InjectedKeys = new();
    private static readonly HashSet<byte> InjectedButtons = new();
    private static string _lastClipboard = "";
    private static Thread? _hookThread;
    private static Dispatcher? _hookDispatcher;
    private static IntPtr _mouseHook, _keyHook;
    private static readonly Native.HookProc MouseProcKeep = MouseProc, KeyProcKeep = KeyProc;

    public static bool Enabled => _stop != null;
    public static bool Connected => _link?.Ready == true;
    public static string Peer { get; private set; } = "";
    public static bool Remote => _remote;
    public static bool Controlled => _controlled;
    public static string Status { get; private set; } = "Tắt";

    /// <summary>On the UI thread when the link or who has the input changes.</summary>
    public static event Action? Changed;

    public static void Start()
    {
        _ui ??= Dispatcher.CurrentDispatcher;
        HiddenPointer.RecoverAfterCrash();
        Import();
        var s = Store.S;
        if (!s.ShareInputEnabled || string.IsNullOrEmpty(s.ShareInputKey) || !s.ShareInputListen && string.IsNullOrWhiteSpace(s.ShareInputPeer))
        {
            SetStatus(s.ShareInputEnabled ? "Chưa đủ cấu hình: cần mã ghép và địa chỉ máy kia (hoặc bật nhận kết nối)" : "Tắt");
            return;
        }
        try { _key = ShareInputCipher.DeriveKey(Unprotect(s.ShareInputKey)); }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or FormatException)
        {
            SetStatus("Mã ghép không đọc được: nhập lại trong Cài đặt");
            return;
        }
        _myEdge = Enum.TryParse<ShareInputEdge>(s.ShareInputEdge, true, out var edge) ? edge : ShareInputEdge.Right;
        _screen = s.ShareInputScreen ?? "";
        _areaAt = 0;  // look the chosen screen up again
        _stop = new CancellationTokenSource();
        Log($"start: other machine is {_myEdge} of {(_screen.Length > 0 ? _screen : "the whole desktop")}; " +
            $"{(s.ShareInputListen ? "listening on " + s.ShareInputPort : "not listening")}; " +
            $"{(string.IsNullOrWhiteSpace(s.ShareInputPeer) ? "not dialing" : "dialing " + s.ShareInputPeer)}; screens: " +
            string.Join(", ", Screens().ConvertAll(x => $"{x.Device}{(x.Primary ? " (main)" : "")} {x.Area.Left},{x.Area.Top} {x.Area.Width}x{x.Area.Height}")));
        var token = _stop.Token;
        StartHooks();
        _ = Task.Run(() => WriteLoop(token));
        _ = Task.Run(() => PingLoop(token));
        if (s.ShareInputListen) _ = Task.Run(() => ListenLoop(s.ShareInputPort, token));
        if (!string.IsNullOrWhiteSpace(s.ShareInputPeer)) _ = Task.Run(() => DialLoop(s.ShareInputPeer.Trim(), s.ShareInputPort, token));
        SetStatus("Đang chờ máy kia");
    }

    public static void Stop()
    {
        GoHome(forced: true);
        ReleaseInjected();
        _controlled = false;
        _stop?.Cancel();
        _stop = null;
        _link?.Close();
        _link = null;
        StopHooks();
        SetStatus("Tắt");
    }

    /// <summary>
    /// For the next 20 seconds, the first edge the pointer is pushed against becomes the way to the other machine:
    /// that screen and side here, and the opposite side on the other machine, which is told at once.
    /// </summary>
    public static void Learn()
    {
        _learnUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 20;
        Log("learning the layout: waiting for the pointer to be pushed against an edge");
        SetStatus("Đẩy chuột vào mép màn hình phía có " + (Peer.Length > 0 ? Peer : "máy kia") + " (trong 20 giây)");
    }

    private static long _learnUntil;

    /// <summary>The pointer pushed against an edge while learning: that screen and side lead to the other machine.</summary>
    private static bool Learned(Native.POINT p)
    {
        if (_learnUntil == 0) return false;
        if (Stopwatch.GetTimestamp() > _learnUntil) { _learnUntil = 0; SetStatus(Connected ? "Đã nối với " + Peer : Status); return false; }
        foreach (var screen in Screens())
            foreach (var side in new[] { ShareInputEdge.Left, ShareInputEdge.Right, ShareInputEdge.Top, ShareInputEdge.Bottom })
                if (Crosses(screen.Area, side, p.X, p.Y))
                {
                    _learnUntil = 0;
                    _screen = screen.Device;
                    _myEdge = side;
                    _areaAt = 0;
                    Post(ShareInputCodec.Layout(ShareInputCodec.Opposite(side)));
                    Log($"learned: the other machine is {side} of {screen.Device}; told it to use {ShareInputCodec.Opposite(side)}");
                    _ui?.BeginInvoke(() =>
                    {
                        Store.S.ShareInputScreen = screen.Device;
                        Store.S.ShareInputEdge = side.ToString();
                        Store.SaveSoon();
                        LayoutChanged?.Invoke();
                    });
                    SetStatus($"Đã đặt: {Peer} ở {Vietnamese(side)} màn này · đẩy chuột ra mép đó để sang");
                    return true;
                }
        return false;
    }

    /// <summary>On the UI thread when the screen or side changed by learning or by the other machine.</summary>
    public static event Action? LayoutChanged;

    public static string Vietnamese(ShareInputEdge edge) => edge switch
    {
        ShareInputEdge.Left => "bên trái", ShareInputEdge.Right => "bên phải", ShareInputEdge.Top => "phía trên", _ => "phía dưới",
    };

    public static void Restart()
    {
        Stop();
        Start();
    }

    /// <summary>Keeps the pairing key on this machine for this Windows user only (DPAPI).</summary>
    public static string Protect(string pairingKey) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(pairingKey.Trim()), null, DataProtectionScope.CurrentUser));

    private static string Unprotect(string stored) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser));

    /// <summary>The saved pairing key in plain text, to copy to the other machine; null when none is saved or it cannot be read.</summary>
    public static string? SavedKey()
    {
        try { return Store.S.ShareInputKey.Length > 0 ? Unprotect(Store.S.ShareInputKey) : null; }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }

    /// <summary>
    /// This machine's IPv4 addresses the other machine can dial: network cards that are up, LAN addresses first,
    /// then the rest (a VPN such as Tailscale). Loopback and self-assigned 169.254 addresses are left out.
    /// </summary>
    public static List<string> Addresses()
    {
        var lan = new List<string>();
        var other = new List<string>();
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                    nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = a.Address.GetAddressBytes();
                    if (b[0] == 127 || (b[0] == 169 && b[1] == 254)) continue;
                    var isLan = b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
                    (isLan ? lan : other).Add(a.Address.ToString());
                }
            }
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { }
        lan.AddRange(other);
        return lan;
    }

    /// <summary>
    /// One-time setup from share-input.json in %APPDATA%\LumenLite or %ProgramData%\LumenLite ({ enabled, peer, listen, edge, port, key }),
    /// written when the link is set up for the person; the key moves into DPAPI and the file is deleted.
    /// </summary>
    private static void Import()
    {
        try
        {
            var importPath = Array.Find(ImportPaths, File.Exists);
            if (importPath == null) return;
            using (var doc = JsonDocument.Parse(File.ReadAllText(importPath)))
            {
                var r = doc.RootElement;
                var s = Store.S;
                if (r.TryGetProperty("enabled", out var e)) s.ShareInputEnabled = e.GetBoolean();
                if (r.TryGetProperty("peer", out var p)) s.ShareInputPeer = p.GetString() ?? "";
                if (r.TryGetProperty("listen", out var l)) s.ShareInputListen = l.GetBoolean();
                if (r.TryGetProperty("edge", out var g)) s.ShareInputEdge = g.GetString() ?? "Right";
                if (r.TryGetProperty("screen", out var sc)) s.ShareInputScreen = sc.GetString() ?? "";
                if (r.TryGetProperty("port", out var o) && o.TryGetInt32(out var port)) s.ShareInputPort = port;
                if (r.TryGetProperty("key", out var k) && k.GetString() is { Length: >= 12 } key) s.ShareInputKey = Protect(key);
            }
            Store.SaveSoon();
            File.Delete(importPath);
            Store.Log("share input: settings imported");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Store.Log("share input import failed: " + ex.Message);
        }
    }

    // ---------------------------------------------------------------- network

    private static async Task ListenLoop(int port, CancellationToken token)
    {
        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
        }
        catch (SocketException ex)
        {
            SetStatus($"Không mở được cổng {port}: {ex.SocketErrorCode}");
            return;
        }
        using var stopListening = token.Register(listener.Stop);
        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(token);
                _ = Task.Run(() => Serve(client, token));
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
            {
                if (token.IsCancellationRequested) return;
            }
        }
    }

    private static async Task DialLoop(string host, int port, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (_link?.Ready != true)
            {
                var client = new TcpClient();
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(3000);
                    await client.ConnectAsync(host, port, timeout.Token);
                    await Serve(client, token);
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
                {
                    client.Dispose();
                    if (_link?.Ready != true) SetStatus($"Chưa nối được {host}:{port}");
                }
            }
            try { await Task.Delay(3000, token); } catch (OperationCanceledException) { return; }
        }
    }

    private static async Task Serve(TcpClient client, CancellationToken token)
    {
        if (_key == null) { client.Dispose(); return; }
        client.NoDelay = true;
        var link = new Link(client, _key);
        try
        {
            link.Send(ShareInputCodec.Hello(Environment.MachineName, link.Challenge));
            while (!token.IsCancellationRequested)
            {
                var message = await link.Read(token);
                if (!link.Ready)
                {
                    if (!Handshake(link, message)) break;
                    continue;
                }
                Handle(message);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or CryptographicException or OperationCanceledException or ObjectDisposedException or AuthenticationTagMismatchException)
        {
            if (ex is CryptographicException or AuthenticationTagMismatchException)
            {
                Store.Log("share input: refused a connection with the wrong pairing key from " + link.Remote);
                Log("refused " + link.Remote + ": wrong pairing key");
                SetStatus("Máy kia dùng mã ghép khác: nhập lại cùng một mã trên cả hai máy");
                await Task.Delay(1000, CancellationToken.None);
            }
        }
        finally
        {
            link.Close();
            if (ReferenceEquals(_link, link)) Dropped();
        }
    }

    private static bool Handshake(Link link, byte[] message)
    {
        switch ((ShareInputMessage)message[0])
        {
            case ShareInputMessage.Hello when message.Length >= 18:
                var (version, challenge, machine) = ShareInputCodec.ReadHello(message);
                if (version != ShareInputCodec.Version) return false;
                link.PeerName = machine;
                link.Send(ShareInputCodec.HelloAck(challenge));
                return true;
            case ShareInputMessage.HelloAck when message.Length == 17 && message.AsSpan(1).SequenceEqual(link.Challenge) && link.PeerName != null:
                link.Ready = true;
                var old = Interlocked.Exchange(ref _link, link);
                old?.Close();
                Peer = link.PeerName;
                SetStatus("Đã nối với " + Peer);
                Log("linked with " + Peer + " at " + link.Remote);
                return true;
            default:
                return false;
        }
    }

    /// <summary>The link went away: input comes home and every key this side pressed for the other is let go.</summary>
    private static void Dropped()
    {
        Log("link dropped");
        _link = null;
        if (_remote) GoHome(forced: false);
        if (_controlled)
        {
            ReleaseInjected();
            _controlled = false;
        }
        if (_stop != null) SetStatus("Mất kết nối với " + (Peer.Length > 0 ? Peer : "máy kia") + ", đang nối lại");
    }

    private static async Task WriteLoop(CancellationToken token)
    {
        try
        {
            await foreach (var message in Outbox.Reader.ReadAllAsync(token))
            {
                try { _link?.Send(message); }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { _link?.Close(); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private static async Task PingLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(1000, token); } catch (OperationCanceledException) { return; }
            var link = _link;
            if (link == null) continue;
            if (link.Ready) Post(ShareInputCodec.Simple(ShareInputMessage.Ping));
            if (Stopwatch.GetElapsedTime(link.LastSeen) > TimeSpan.FromSeconds(5)) link.Close();  // quiet link: input comes home
        }
    }

    private static void Post(byte[] message)
    {
        if (_link?.Ready == true) Outbox.Writer.TryWrite(message);
    }

    // ---------------------------------------------------------------- the other machine drives this one

    private static void Handle(byte[] m)
    {
        switch ((ShareInputMessage)m[0])
        {
            case ShareInputMessage.Ping:
                break;
            case ShareInputMessage.Layout when m.Length == 2 && m[1] <= 3:
                // The other machine learned where it sits: this side becomes the opposite edge of the whole desktop.
                _myEdge = (ShareInputEdge)m[1];
                _screen = "";
                _areaAt = 0;
                Log($"{Peer} set the layout: it is {_myEdge} of this desktop");
                _ui?.BeginInvoke(() =>
                {
                    Store.S.ShareInputEdge = _myEdge.ToString();
                    Store.S.ShareInputScreen = "";
                    Store.SaveSoon();
                    LayoutChanged?.Invoke();
                });
                break;
            case ShareInputMessage.Enter when m.Length == 6:
                if (_remote) GoHome(forced: true);
                var (edge, along) = ShareInputCodec.ReadCross(m);
                _entryEdge = edge;
                _controlled = true;
                var p = OnEdge(edge, along, 3);
                Native.SetCursorPos(p.X, p.Y);
                SetStatus(Peer + " đang dùng chuột và bàn phím của máy này");
                Log($"{Peer} came in at {edge} {along:0.00}");
                break;
            case ShareInputMessage.Leave when m.Length == 6:
                if (_remote) GoHome(forced: false, along: ShareInputCodec.ReadCross(m).Along);
                break;
            case ShareInputMessage.Move when m.Length == 5 && _controlled:
                var (dx, dy) = ShareInputCodec.ReadMove(m);
                MoveBy(dx, dy);
                break;
            case ShareInputMessage.Button when m.Length == 3 && _controlled:
                InjectButton(m[1], m[2] == 1);
                break;
            case ShareInputMessage.Wheel when m.Length == 4 && _controlled:
                Inject.Mouse(0, 0, (uint)(short)BitConverter.ToInt16(m, 1), m[3] == 1 ? Native.MOUSEEVENTF_HWHEEL : Native.MOUSEEVENTF_WHEEL);
                break;
            case ShareInputMessage.Key when m.Length == 6 && _controlled:
                var (vk, scan, up, ext) = ShareInputCodec.ReadKey(m);
                lock (InjectedKeys)
                    if (up) InjectedKeys.Remove((vk, scan, ext)); else InjectedKeys.Add((vk, scan, ext));
                Inject.Key(vk, scan, up, ext);
                break;
            case ShareInputMessage.ReleaseAll:
                ReleaseInjected();
                break;
            case ShareInputMessage.Clipboard:
                var text = ShareInputCodec.ReadClipboard(m);
                _ui?.BeginInvoke(() =>
                {
                    try
                    {
                        System.Windows.Clipboard.SetText(text);
                        _lastClipboard = text;
                    }
                    catch (Exception ex) when (ex is COMException or ExternalException) { }
                });
                break;
        }
    }

    /// <summary>Moves the pointer here; past the edge the other machine sits behind, the input goes back to it.</summary>
    private static void MoveBy(int dx, int dy)
    {
        Native.GetCursorPos(out var cur);
        var v = Native.Virtual();
        var area = Area();
        int x = cur.X + dx, y = cur.Y + dy;
        var back = _entryEdge switch
        {
            ShareInputEdge.Left => x < area.Left,
            ShareInputEdge.Right => x > area.Right - 1,
            ShareInputEdge.Top => y < area.Top,
            _ => y > area.Bottom - 1,
        } && Crosses(area, _entryEdge, cur.X, cur.Y);
        if (back)
        {
            _controlled = false;
            ReleaseInjected();
            var along = Along(area, _entryEdge, cur);
            Post(ShareInputCodec.Cross(ShareInputMessage.Leave, _entryEdge, along));
            Log($"input went back to {Peer} at {_entryEdge} {along:0.00}");
            // Off the edge, so a mouse here that shakes a pixel on the desk does not send the input straight back.
            var rest = OnEdge(_entryEdge, along, RestInset);
            Native.SetCursorPos(rest.X, rest.Y);
            SendClipboard();
            SetStatus("Đã nối với " + Peer);
            return;
        }
        x = Math.Clamp(x, v.Left, v.Right - 1);
        y = Math.Clamp(y, v.Top, v.Bottom - 1);
        // Absolute, so Windows does not apply pointer acceleration a second time.
        Inject.Mouse((x - v.Left) * 65535 / Math.Max(1, v.Width - 1), (y - v.Top) * 65535 / Math.Max(1, v.Height - 1), 0,
            Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK);
    }

    private static void InjectButton(byte button, bool down)
    {
        lock (InjectedButtons)
            if (down) InjectedButtons.Add(button); else InjectedButtons.Remove(button);
        var (flag, data) = button switch
        {
            0 => (down ? Native.MOUSEEVENTF_LEFTDOWN : Native.MOUSEEVENTF_LEFTUP, 0u),
            1 => (down ? Native.MOUSEEVENTF_RIGHTDOWN : Native.MOUSEEVENTF_RIGHTUP, 0u),
            2 => (down ? Native.MOUSEEVENTF_MIDDLEDOWN : Native.MOUSEEVENTF_MIDDLEUP, 0u),
            3 => (down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP, 1u),
            _ => (down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP, 2u),
        };
        Inject.Mouse(0, 0, data, flag);
    }

    /// <summary>Lets go of every key and button the other machine pressed here, so nothing stays held.</summary>
    private static void ReleaseInjected()
    {
        List<(ushort, ushort, bool)> keys;
        lock (InjectedKeys) { keys = new(InjectedKeys); InjectedKeys.Clear(); }
        foreach (var (vk, scan, ext) in keys) Inject.Key(vk, scan, up: true, ext);
        List<byte> buttons;
        lock (InjectedButtons) { buttons = new(InjectedButtons); }
        foreach (var b in buttons) InjectButton(b, down: false);
    }

    // ---------------------------------------------------------------- this machine drives the other one

    private static void StartHooks()
    {
        using var ready = new ManualResetEventSlim();
        _hookThread = new Thread(() =>
        {
            _hookDispatcher = Dispatcher.CurrentDispatcher;
            var module = Native.GetModuleHandle(Process.GetCurrentProcess().MainModule!.ModuleName);
            _mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, MouseProcKeep, module, 0);
            _keyHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, KeyProcKeep, module, 0);
            if (_mouseHook == IntPtr.Zero || _keyHook == IntPtr.Zero) Store.Log("share input hooks failed: " + Marshal.GetLastWin32Error());
            ready.Set();
            Dispatcher.Run();
            if (_mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_mouseHook);
            if (_keyHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_keyHook);
            _mouseHook = _keyHook = IntPtr.Zero;
        })
        { IsBackground = true, Name = "LumenLite share input hooks", Priority = ThreadPriority.Highest };
        _hookThread.SetApartmentState(ApartmentState.STA);
        _hookThread.Start();
        ready.Wait(2000);
    }

    private static void StopHooks()
    {
        _hookDispatcher?.InvokeShutdown();
        _hookThread?.Join(1000);
        _hookThread = null;
        _hookDispatcher = null;
    }

    private static IntPtr MouseProc(int code, IntPtr message, IntPtr data)
    {
        // Every mouse event in Windows waits for this: leave at once unless the link is up.
        if (code < 0 || _link?.Ready != true) return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
        var info = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(data);
        if ((info.flags & Native.LLMHF_INJECTED) != 0) return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
        var msg = message.ToInt32();
        if (!_remote)
        {
            // The other machine drives this one, yet this machine's own mouse moved or clicked: someone is here.
            if (_controlled && LocalUse(msg, info.pt)) TakeBack();
            if (msg == Native.WM_MOUSEMOVE && !_controlled && Learned(info.pt))
                return Native.CallNextHookEx(IntPtr.Zero, code, message, data);  // learned; the next push crosses
            if (msg == Native.WM_MOUSEMOVE && !_controlled && AtEdge(info.pt, out var along) && Pushed(info.pt) && !ButtonsDown())
            {
                GoRemote(along);
                return (IntPtr)1;
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
        }
        switch (msg)
        {
            case Native.WM_MOUSEMOVE:
                int dx = info.pt.X - _park.X, dy = info.pt.Y - _park.Y;
                if (dx != 0 || dy != 0) Post(ShareInputCodec.Move(dx, dy));
                break;
            case Native.WM_LBUTTONDOWN: Post(ShareInputCodec.Button(0, true)); break;
            case Native.WM_LBUTTONUP: Post(ShareInputCodec.Button(0, false)); break;
            case Native.WM_RBUTTONDOWN: Post(ShareInputCodec.Button(1, true)); break;
            case Native.WM_RBUTTONUP: Post(ShareInputCodec.Button(1, false)); break;
            case Native.WM_MBUTTONDOWN: Post(ShareInputCodec.Button(2, true)); break;
            case Native.WM_MBUTTONUP: Post(ShareInputCodec.Button(2, false)); break;
            case Native.WM_XBUTTONDOWN: Post(ShareInputCodec.Button((byte)((info.mouseData >> 16) == 1 ? 3 : 4), true)); break;
            case Native.WM_XBUTTONUP: Post(ShareInputCodec.Button((byte)((info.mouseData >> 16) == 1 ? 3 : 4), false)); break;
            case Native.WM_MOUSEWHEEL: Post(ShareInputCodec.Wheel((short)(info.mouseData >> 16), false)); break;
            case Native.WM_MOUSEHWHEEL: Post(ShareInputCodec.Wheel((short)(info.mouseData >> 16), true)); break;
        }
        return (IntPtr)1;  // held back here: the other machine has the input
    }

    private static IntPtr KeyProc(int code, IntPtr message, IntPtr data)
    {
        if (code < 0 || (!_remote && !_controlled)) return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
        var info = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(data);
        if ((info.flags & Native.LLKHF_INJECTED) != 0) return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
        var up = (info.flags & Native.LLKHF_UP) != 0;
        if (!_remote)
        {
            // A key typed on this machine's own keyboard while the other machine drives it: someone is here.
            if (!up) TakeBack();
            return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
        }
        var vk = (ushort)info.vkCode;
        // Held-back keys never reach Windows' key state, so Ctrl and Alt are followed here for the way home.
        if (vk is 0x11 or 0xA2 or 0xA3) _ctrl = !up;
        if (vk is 0x12 or 0xA4 or 0xA5) _alt = !up;
        if (!up && vk == 0x24 && _ctrl && _alt)  // Ctrl+Alt+Home: input comes home whatever the other machine does
        {
            GoHome(forced: true);
            return (IntPtr)1;
        }
        Post(ShareInputCodec.Key(vk, (ushort)info.scanCode, up, (info.flags & Native.LLKHF_EXTENDED) != 0));
        return (IntPtr)1;
    }

    private static bool AtEdge(Native.POINT p, out float along)
    {
        var a = Area();
        along = Along(a, _myEdge, p);
        if (Crosses(a, _myEdge, p.X, p.Y)) return true;
        if (Stopwatch.GetElapsedTime(_lastMiss) > TimeSpan.FromSeconds(10))
            foreach (var screen in Screens())
                foreach (var side in new[] { ShareInputEdge.Left, ShareInputEdge.Right, ShareInputEdge.Top, ShareInputEdge.Bottom })
                    if (Crosses(screen.Area, side, p.X, p.Y))
                    {
                        _lastMiss = Stopwatch.GetTimestamp();
                        Log($"pointer pushed against {side} of {screen.Device}{(screen.Primary ? " (main)" : "")} at {p.X},{p.Y}; " +
                            $"the link leads from {_myEdge} of {(_screen.Length > 0 ? _screen : "the whole desktop")}");
                        return false;
                    }
        return false;
    }

    /// <summary>How far inside the edge the pointer rests after the input comes back over it.</summary>
    private const int RestInset = 24;

    /// <summary>
    /// A real push through the edge rather than a mouse shaking on the desk: the pointer is a few pixels past the edge,
    /// or it is pressed against it a second time within 400 ms.
    /// </summary>
    private static bool Pushed(Native.POINT p)
    {
        var a = Area();
        var depth = _myEdge switch
        {
            ShareInputEdge.Left => a.Left - p.X,
            ShareInputEdge.Right => p.X - (a.Right - 1),
            ShareInputEdge.Top => a.Top - p.Y,
            _ => p.Y - (a.Bottom - 1),
        };
        var again = Stopwatch.GetElapsedTime(_lastEdgeHit) < TimeSpan.FromMilliseconds(400);
        _lastEdgeHit = Stopwatch.GetTimestamp();
        return depth >= 3 || again;
    }

    private static long _lastEdgeHit;

    /// <summary>This machine's own mouse used while the other machine drives it: a click, or 12 pixels of movement within half a second.</summary>
    private static bool LocalUse(int msg, Native.POINT p)
    {
        if (msg is Native.WM_LBUTTONDOWN or Native.WM_RBUTTONDOWN or Native.WM_MBUTTONDOWN or Native.WM_XBUTTONDOWN) return true;
        if (msg != Native.WM_MOUSEMOVE) return false;
        Native.GetCursorPos(out var cur);
        if (Stopwatch.GetElapsedTime(_localMoveAt) > TimeSpan.FromMilliseconds(500)) _localMoved = 0;
        _localMoveAt = Stopwatch.GetTimestamp();
        _localMoved += Math.Abs(p.X - cur.X) + Math.Abs(p.Y - cur.Y);
        return _localMoved >= 12;
    }

    private static long _localMoveAt;
    private static int _localMoved;

    /// <summary>
    /// The person is at this machine: it stops taking the other machine's input, and the other machine gets its own
    /// input back, as if the pointer had crossed back.
    /// </summary>
    private static void TakeBack()
    {
        if (!_controlled) return;
        _controlled = false;
        _localMoved = 0;
        ReleaseInjected();
        Native.GetCursorPos(out var cur);
        var along = Along(Area(), _entryEdge, cur);
        Post(ShareInputCodec.Cross(ShareInputMessage.Leave, _entryEdge, along));
        Log($"this machine's own mouse or keyboard was used: took the input back from {Peer}");
        SetStatus("Đã nối với " + Peer);
    }

    private static long _lastMiss;
    private static readonly string LogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LumenLite", "share-input.log");

    /// <summary>What the link did, in %ProgramData%\LumenLite\share-input.log (kept under 256 KB).</summary>
    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 256 * 1024) File.Delete(LogPath);
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The pointer at or past <paramref name="edge"/> of <paramref name="a"/>, within that edge's span, where no other
    /// screen of this machine goes on: the place the other machine sits.
    /// </summary>
    private static bool Crosses(Native.Bounds a, ShareInputEdge edge, int x, int y)
    {
        var (at, beyond) = edge switch
        {
            ShareInputEdge.Left => (x <= a.Left && y >= a.Top && y < a.Bottom, new Native.POINT { X = a.Left - 1, Y = y }),
            ShareInputEdge.Right => (x >= a.Right - 1 && y >= a.Top && y < a.Bottom, new Native.POINT { X = a.Right, Y = y }),
            ShareInputEdge.Top => (y <= a.Top && x >= a.Left && x < a.Right, new Native.POINT { X = x, Y = a.Top - 1 }),
            _ => (y >= a.Bottom - 1 && x >= a.Left && x < a.Right, new Native.POINT { X = x, Y = a.Bottom }),
        };
        return at && Native.MonitorFromPoint(beyond, 0 /* MONITOR_DEFAULTTONULL */) == IntPtr.Zero;
    }

    private static float Along(Native.Bounds a, ShareInputEdge edge, Native.POINT p) =>
        Math.Clamp(edge is ShareInputEdge.Left or ShareInputEdge.Right
            ? (float)(p.Y - a.Top) / Math.Max(1, a.Height - 1) : (float)(p.X - a.Left) / Math.Max(1, a.Width - 1), 0f, 1f);

    /// <summary>The chosen screen, or the whole desktop when none is chosen or it is not connected now.</summary>
    private static Native.Bounds Area()
    {
        // Asked on every pointer move: the screens are looked up again at most every two seconds.
        if (Stopwatch.GetElapsedTime(_areaAt) < TimeSpan.FromSeconds(2)) return _area;
        var area = Native.Virtual();
        if (_screen.Length > 0)
            foreach (var screen in Screens())
                if (screen.Device.Equals(_screen, StringComparison.OrdinalIgnoreCase)) { area = screen.Area; break; }
        _area = area;
        _areaAt = Stopwatch.GetTimestamp();
        return area;
    }

    private static Native.Bounds _area;
    private static long _areaAt;

    /// <summary>This machine's screens, in physical pixels, the main one first.</summary>
    public static List<(string Device, Native.Bounds Area, bool Primary)> Screens()
    {
        var list = new List<(string, Native.Bounds, bool)>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new Native.MONITORINFOEX { cbSize = Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (Native.GetMonitorInfo(monitor, ref info))
            {
                var r = info.rcMonitor;
                list.Add((info.szDevice, new Native.Bounds(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top), (info.dwFlags & 1) != 0));
            }
            return true;
        }, IntPtr.Zero);
        list.Sort((a, b) => b.Item3.CompareTo(a.Item3) != 0 ? b.Item3.CompareTo(a.Item3) : a.Item2.Left.CompareTo(b.Item2.Left));
        return list;
    }

    private static bool ButtonsDown() =>
        (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x02) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x04) & 0x8000) != 0;

    private static void GoRemote(float along)
    {
        Log($"input went to {Peer} at {_myEdge} {along:0.00}");
        _remote = true;
        _ctrl = _alt = false;
        // The local pointer waits in the middle of the main screen; every move from there is sent as a step.
        _park = new Native.POINT { X = Native.GetSystemMetrics(0) / 2, Y = Native.GetSystemMetrics(1) / 2 };
        Native.SetCursorPos(_park.X, _park.Y);
        HiddenPointer.Hide();  // the pointer here is not where the work is: do not leave it in the middle of the screen
        Post(ShareInputCodec.Cross(ShareInputMessage.Enter, ShareInputCodec.Opposite(_myEdge), along));
        SendClipboard();
        SetStatus("Chuột và bàn phím đang ở " + Peer + " · Ctrl+Alt+Home để về");
    }

    private static void GoHome(bool forced, float? along = null)
    {
        if (!_remote) return;
        _remote = false;
        HiddenPointer.Show();
        _ctrl = _alt = false;
        if (forced) Post(ShareInputCodec.Simple(ShareInputMessage.ReleaseAll));
        if (along is { } a)
        {
            var p = OnEdge(_myEdge, a, RestInset);
            Native.SetCursorPos(p.X, p.Y);
        }
        SetStatus(_link?.Ready == true ? "Đã nối với " + Peer : "Mất kết nối với " + Peer);
    }

    /// <summary>A point <paramref name="inset"/> pixels inside the given edge of this machine's whole desktop.</summary>
    private static Native.POINT OnEdge(ShareInputEdge edge, float along, int inset)
    {
        var v = Area();
        int x = v.Left + (int)(along * (v.Width - 1)), y = v.Top + (int)(along * (v.Height - 1));
        return edge switch
        {
            ShareInputEdge.Left => new Native.POINT { X = v.Left + inset, Y = y },
            ShareInputEdge.Right => new Native.POINT { X = v.Right - 1 - inset, Y = y },
            ShareInputEdge.Top => new Native.POINT { X = x, Y = v.Top + inset },
            _ => new Native.POINT { X = x, Y = v.Bottom - 1 - inset },
        };
    }

    /// <summary>Text on this clipboard follows the pointer to the other machine (up to 512 KB).</summary>
    private static void SendClipboard()
    {
        _ui?.BeginInvoke(() =>
        {
            try
            {
                if (!System.Windows.Clipboard.ContainsText()) return;
                var text = System.Windows.Clipboard.GetText();
                if (text.Length == 0 || text.Length > 512 * 1024 || text == _lastClipboard) return;
                _lastClipboard = text;
                Post(ShareInputCodec.Clipboard(text));
            }
            catch (Exception ex) when (ex is COMException or ExternalException) { }
        });
    }

    private static void SetStatus(string text)
    {
        var ui = _ui;
        if (ui == null) { Status = text; return; }
        ui.BeginInvoke(() =>
        {
            Status = text;
            Changed?.Invoke();
        });
    }

    /// <summary>
    /// Hides this machine's pointer while the other machine has the input, by putting a blank image in place of every
    /// system pointer shape; Windows' own scheme comes back with SPI_SETCURSORS. A marker file and exit and crash
    /// handlers make sure the pointer always comes back, even if LumenLite stops while it is hidden.
    /// </summary>
    private static class HiddenPointer
    {
        private static readonly uint[] Shapes =
        {
            32512, 32513, 32514, 32515, 32516, 32640, 32641, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651, 32671, 32672,
        };
        private static readonly string Marker = Path.Combine(Store.Folder, "pointer-hidden");
        private static int _hidden;
        private static bool _hooked;

        public static void Hide()
        {
            if (Interlocked.Exchange(ref _hidden, 1) == 1) return;
            if (!_hooked)
            {
                _hooked = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Show();
                AppDomain.CurrentDomain.UnhandledException += (_, _) => Show();
            }
            try { File.WriteAllText(Marker, DateTime.Now.ToString("O")); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            var and = new byte[32 * 4];
            Array.Fill(and, (byte)0xFF);  // every pixel keeps the screen under it
            var xor = new byte[32 * 4];
            var blank = Native.CreateCursor(IntPtr.Zero, 0, 0, 32, 32, and, xor);
            if (blank == IntPtr.Zero) return;
            foreach (var shape in Shapes)
                Native.SetSystemCursor(Native.CopyIcon(blank), shape);  // Windows takes the copy it is given
            Native.DestroyCursor(blank);
        }

        public static void Show()
        {
            if (Interlocked.Exchange(ref _hidden, 0) == 0) return;
            Restore();
        }

        /// <summary>A pointer left hidden by a LumenLite that stopped while it was hidden comes back at the next start.</summary>
        public static void RecoverAfterCrash()
        {
            if (File.Exists(Marker)) Restore();
        }

        private static void Restore()
        {
            Native.SystemParametersInfo(0x0057 /* SPI_SETCURSORS */, 0, IntPtr.Zero, 0);
            try { File.Delete(Marker); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---------------------------------------------------------------- the link

    private sealed class Link
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly ShareInputCipher _cipher;
        private readonly object _write = new();
        public readonly byte[] Challenge = RandomNumberGenerator.GetBytes(16);
        public string? PeerName;
        public volatile bool Ready;
        public long LastSeen = Stopwatch.GetTimestamp();
        public string Remote => _client.Client.RemoteEndPoint?.ToString() ?? "?";

        public Link(TcpClient client, byte[] key)
        {
            _client = client;
            _stream = client.GetStream();
            _cipher = new ShareInputCipher(key);
        }

        public void Send(byte[] plain)
        {
            lock (_write)
            {
                var frame = _cipher.Seal(plain);
                _stream.Write(frame);
            }
        }

        public async Task<byte[]> Read(CancellationToken token)
        {
            var head = new byte[4];
            await _stream.ReadExactlyAsync(head, token);
            var length = BitConverter.ToInt32(head);
            if (length < 29 || length > ShareInputCipher.MaxPlain + 28) throw new InvalidDataException("bad frame length");
            var body = new byte[length];
            await _stream.ReadExactlyAsync(body, token);
            var plain = _cipher.Open(body);
            if (plain.Length == 0) throw new InvalidDataException("empty message");
            LastSeen = Stopwatch.GetTimestamp();
            return plain;
        }

        public void Close()
        {
            Ready = false;
            try { _client.Close(); } catch (SocketException) { }
        }
    }

    // ---------------------------------------------------------------- Windows

    private static class Inject
    {
        public static void Mouse(int dx, int dy, uint data, uint flags)
        {
            var input = new Native.INPUT { type = 0, u = new Native.InputUnion { mi = new Native.MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } } };
            Native.SendInput(1, new[] { input }, Marshal.SizeOf<Native.INPUT>());
        }

        public static void Key(ushort vk, ushort scan, bool up, bool extended)
        {
            var flags = (up ? Native.KEYEVENTF_KEYUP : 0) | (extended ? Native.KEYEVENTF_EXTENDEDKEY : 0);
            var input = new Native.INPUT { type = 1, u = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } } };
            Native.SendInput(1, new[] { input }, Marshal.SizeOf<Native.INPUT>());
        }
    }

    internal static class Native
    {
        public const int WH_MOUSE_LL = 14, WH_KEYBOARD_LL = 13;
        public const int WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205,
            WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208, WM_MOUSEWHEEL = 0x020A, WM_XBUTTONDOWN = 0x020B, WM_XBUTTONUP = 0x020C, WM_MOUSEHWHEEL = 0x020E;
        public const uint LLMHF_INJECTED = 0x1, LLKHF_EXTENDED = 0x1, LLKHF_INJECTED = 0x10, LLKHF_UP = 0x80;
        public const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004, MOUSEEVENTF_RIGHTDOWN = 0x0008,
            MOUSEEVENTF_RIGHTUP = 0x0010, MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040, MOUSEEVENTF_XDOWN = 0x0080,
            MOUSEEVENTF_XUP = 0x0100, MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x1000, MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
        public const uint KEYEVENTF_EXTENDEDKEY = 0x1, KEYEVENTF_KEYUP = 0x2;

        public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] public struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Explicit)] public struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
        [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public InputUnion u; }

        public readonly record struct Bounds(int Left, int Top, int Width, int Height)
        {
            public int Right => Left + Width;
            public int Bottom => Top + Height;
        }

        /// <summary>The whole desktop over every screen, in physical pixels (LumenLite is per-monitor DPI aware).</summary>
        public static Bounds Virtual() => new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int idHook, HookProc fn, IntPtr module, uint threadId);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr CreateCursor(IntPtr instance, int hotX, int hotY, int width, int height, byte[] and, byte[] xor);
        [DllImport("user32.dll")] public static extern IntPtr CopyIcon(IntPtr icon);
        [DllImport("user32.dll")] public static extern bool DestroyCursor(IntPtr cursor);
        [DllImport("user32.dll")] public static extern bool SetSystemCursor(IntPtr cursor, uint id);
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor, rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
        }
        public delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);
        [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT point, uint flags);
        [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint action, uint param, IntPtr data, uint winIni);
        [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint count, INPUT[] inputs, int size);
    }
}
