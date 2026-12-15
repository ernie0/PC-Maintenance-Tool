using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using PcMaintenance.Remote.Agent.Capture;
using PcMaintenance.Remote.Agent.Input;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.SecureDesktop;

/// <summary>
/// 安全桌面程式：由被控端系統服務以系統帳號啟動在使用者的工作階段裡（<c>RemoteAssistAgent.exe --secure-desktop-helper</c>）。
/// 只做三件事：出現 UAC、鎖定畫面等安全桌面時擷取畫面、把鍵盤滑鼠送進安全桌面、請服務送出 Ctrl+Alt+Del。
/// 不連網路，只透過本機通道服務同一個工作階段裡的被控端；而且每件事都要先通過 <see cref="SecureDesktopGrant"/>
/// （控制端在系統管理員鎖定的已配對清單裡、當場簽了這裡出的題目）。被控端本身仍以登入者的權限執行。
/// </summary>
public sealed class SecureDesktopHelper(IPairedControllers paired, TimeProvider? time = null)
{
    private const int MaxFramesPerSecond = 15;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public static bool RunningAsSystem
    {
        get { using var id = WindowsIdentity.GetCurrent(); return id.IsSystem; }
    }

    /// <summary>
    /// 一直服務到取消。通道名稱被別的程式先占走（建立失敗）時，隔幾秒再試；
    /// 被控端那邊會檢查通道的擁有者是系統帳號，搶先建立的假通道它不會用。
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        int session = Process.GetCurrentProcess().SessionId;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try { server = CreateServer(session); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { await Task.Delay(3000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            await using (server)
            {
                try { await server.WaitForConnectionAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                try { await ServeAsync(server, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException) { /* 被控端斷了，等下一個 */ }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
        }
    }

    /// <summary>通道緩衝：題目、狀態這類小訊息寫了就走，不必等對方讀；大的畫面仍會等對方讀完。</summary>
    private const int PipeBufferSize = 64 * 1024;

    private static NamedPipeServerStream CreateServer(int session)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = new PipeSecurity();
        security.SetOwner(system);
        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        // 只讓這個工作階段登入的帳號連進來（讀寫，不能另開同名通道）；沒有人登入時只有系統帳號能連。
        if (SessionUser(session) is { } user)
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(HelperPipe.PipeName(session), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, PipeBufferSize, PipeBufferSize, security);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var conn = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = conn.Token;
        var connection = new Connection(pipe, new SecureDesktopGrant(paired, time: _time));

        var capture = new Thread(() => connection.CaptureLoop(token)) { IsBackground = true, Name = "secure-desktop-capture" };
        var input = new Thread(() => connection.InputLoop(token)) { IsBackground = true, Name = "secure-desktop-input" };
        capture.Start();
        input.Start();
        try
        {
            var status = connection.StatusLoopAsync(token);
            var read = connection.ReadLoopAsync(token);
            await Task.WhenAny(status, read).ConfigureAwait(false);
            conn.Cancel();
            await Task.WhenAll(status.ContinueWith(_ => { }, TaskScheduler.Default), read.ContinueWith(_ => { }, TaskScheduler.Default)).ConfigureAwait(false);
        }
        finally
        {
            conn.Cancel();
            connection.CompleteInput();
            capture.Join(TimeSpan.FromSeconds(3));
            input.Join(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>一個被控端連線的狀態。</summary>
    private sealed class Connection(Stream pipe, SecureDesktopGrant grant)
    {
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly BlockingCollection<InputEvent> _inputs = new(boundedCapacity: 512);
        private volatile bool _secure;
        private volatile int _monitor;
        private volatile MonitorInfo? _bounds;
        private LeaseState _lastResult = LeaseState.None;
        private long _lastSasMs;

        private bool Allowed => _secure && grant.Active;

        private async Task SendAsync(HelperMessage kind, byte[] payload, CancellationToken ct)
        {
            await _write.WaitAsync(ct).ConfigureAwait(false);
            try { await HelperPipe.WriteAsync(pipe, kind, payload, ct).ConfigureAwait(false); }
            finally { _write.Release(); }
        }

        private LeaseState CurrentLease => grant.Active ? LeaseState.Granted
            : _lastResult == LeaseState.Granted ? LeaseState.None : _lastResult;

        public async Task ReadLoopAsync(CancellationToken ct)
        {
            await SendAsync(HelperMessage.Challenge, grant.NewChallenge(), ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                var msg = await HelperPipe.ReadAsync(pipe, ct).ConfigureAwait(false);
                if (msg is null) return;
                var (kind, payload) = msg.Value;
                switch (kind)
                {
                    case HelperMessage.Proof:
                        _lastResult = grant.Verify(payload);
                        await SendAsync(HelperMessage.Status, HelperPipe.EncodeStatus(_secure, CurrentLease), ct).ConfigureAwait(false);
                        break;
                    case HelperMessage.Input:
                        if (Allowed && InputEvent.TryDecode(payload, out var ev)) _inputs.TryAdd(ev);
                        break;
                    case HelperMessage.SendSas:
                        long now = Environment.TickCount64;
                        if (grant.Active && now - _lastSasMs >= 1000)
                        {
                            _lastSasMs = now;
                            SasSignal.Trigger();
                        }
                        break;
                    case HelperMessage.Monitor:
                        if (HelperPipe.TryDecodeInt(payload, out int index) && index >= 0) _monitor = index;
                        break;
                }
            }
        }

        /// <summary>每 250 毫秒看一次目前是不是安全桌面；有變化（或每秒）回報被控端，授權快到期時出新題目。</summary>
        public async Task StatusLoopAsync(CancellationToken ct)
        {
            bool? lastSecure = null;
            LeaseState? lastLease = null;
            long lastStatus = 0, lastChallenge = Environment.TickCount64;
            while (!ct.IsCancellationRequested)
            {
                _secure = InputDesktop.IsSecure(InputDesktop.CurrentName());
                LeaseState lease = CurrentLease;
                long now = Environment.TickCount64;
                if (_secure != lastSecure || lease != lastLease || now - lastStatus >= 1000)
                {
                    await SendAsync(HelperMessage.Status, HelperPipe.EncodeStatus(_secure, lease), ct).ConfigureAwait(false);
                    (lastSecure, lastLease, lastStatus) = (_secure, lease, now);
                }
                // 還沒授權或快到期：每 10 秒出一次題；明確被拒（沒鎖定、沒配對）時放慢到 30 秒，設定可能隨後改好。
                long interval = lease is LeaseState.NotLocked or LeaseState.NotPaired or LeaseState.BadProof or LeaseState.NotThisComputer
                    ? 30_000 : 10_000;
                if (grant.NeedsRenewal && now - lastChallenge >= interval)
                {
                    lastChallenge = now;
                    await SendAsync(HelperMessage.Challenge, grant.NewChallenge(), ct).ConfigureAwait(false);
                }
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }

        /// <summary>安全桌面而且有授權時，在這條執行緒切到安全桌面擷取畫面送回被控端（最多每秒 15 張，畫面不動時每秒送一張）。</summary>
        public void CaptureLoop(CancellationToken ct)
        {
            InputDesktop.Attachment? attachment = null;
            DesktopDuplicator? capturer = null;
            byte[] nv12 = [];
            int capturedMonitor = -1;
            long lastSent = 0;
            bool pending = false;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (!Allowed)
                    {
                        capturer?.Dispose();
                        capturer = null;
                        ct.WaitHandle.WaitOne(200);
                        continue;
                    }

                    string? name = InputDesktop.CurrentName();
                    if (capturer is null || attachment is null || name != attachment.Name || capturedMonitor != _monitor)
                    {
                        capturer?.Dispose();
                        capturer = null;
                        try
                        {
                            var next = InputDesktop.Attachment.AttachCurrentThread();
                            attachment?.Dispose();
                            attachment = next;
                            int wanted = _monitor;
                            capturer = new DesktopDuplicator(wanted < DesktopDuplicator.ListMonitors().Count ? wanted : 0);
                            capturedMonitor = wanted;
                            nv12 = new byte[capturer.Nv12Size];
                            _bounds = capturer.Monitor;
                            pending = true;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            capturer?.Dispose();
                            capturer = null;
                            ct.WaitHandle.WaitOne(500);
                            continue;
                        }
                    }

                    try
                    {
                        if (!capturer.TryGetNv12(100, nv12, out bool updated))
                        {
                            nv12 = new byte[capturer.Nv12Size];
                            _bounds = capturer.Monitor;
                            updated = true;
                        }
                        pending |= updated;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        capturer.Dispose();
                        capturer = null;
                        ct.WaitHandle.WaitOne(100);
                        continue;
                    }

                    long now = Environment.TickCount64;
                    if ((pending && now - lastSent >= 1000 / MaxFramesPerSecond) || now - lastSent >= 1000)
                    {
                        SendAsync(HelperMessage.Frame, HelperPipe.EncodeFrame(capturer.Width, capturer.Height, nv12), ct)
                            .GetAwaiter().GetResult();
                        lastSent = now;
                        pending = false;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* 通道斷了 */ }
            finally
            {
                capturer?.Dispose();
                attachment?.Dispose();
            }
        }

        /// <summary>在這條執行緒切到目前的輸入桌面，把（已確認有授權的）鍵盤滑鼠送進去。</summary>
        public void InputLoop(CancellationToken ct)
        {
            InputDesktop.Attachment? attachment = null;
            var injector = new InputInjector();
            try
            {
                foreach (var ev in _inputs.GetConsumingEnumerable(ct))
                {
                    if (!Allowed) continue;
                    string? name = InputDesktop.CurrentName();
                    if (attachment is null || name != attachment.Name)
                    {
                        try
                        {
                            var next = InputDesktop.Attachment.AttachCurrentThread();
                            attachment?.Dispose();
                            attachment = next;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) { continue; }
                    }
                    var bounds = _bounds ?? DesktopDuplicator.ListMonitors().FirstOrDefault(m => m.IsPrimary);
                    if (bounds is not null) injector.SetMonitorBounds(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
                    try { injector.Inject(ev); } catch (Exception ex) when (ex is not OperationCanceledException) { }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                try { injector.ReleaseAll(); } catch { }
                attachment?.Dispose();
            }
        }

        public void CompleteInput()
        {
            try { _inputs.CompleteAdding(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>這個工作階段登入的帳號；沒有人登入（或不是以系統帳號執行）時為 null。</summary>
    private static SecurityIdentifier? SessionUser(int session)
    {
        if (!WTSQueryUserToken((uint)session, out IntPtr token)) return null;
        try
        {
            using var identity = new WindowsIdentity(token);
            return identity.User;
        }
        finally { CloseHandle(token); }
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>
/// 請被控端服務送出 Ctrl+Alt+Del。Windows 只讓服務送這組按鍵（SendSAS），所以服務開一個只有系統帳號能用的事件，
/// 安全桌面程式（也是系統帳號）設定它，服務收到就送出。
/// </summary>
public static class SasSignal
{
    public const string EventName = @"Global\PcMaintRemoteAssist.SendSAS";

    public static bool Trigger()
    {
        if (!EventWaitHandle.TryOpenExisting(EventName, out var handle)) return false;
        using (handle) return handle.Set();
    }
}
