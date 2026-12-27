using System.Buffers.Binary;
using Octopus.Remote.Transport;

namespace Octopus.Remote.Relay;

/// <summary>
/// Ordered node stream with an already-authorized standby. Only cumulative receipts cross the relay until a failure.
/// A final receipt in each direction freezes the cutover point; replay the missing ciphertext, never the desktop RPCs.
/// </summary>
internal sealed class DesktopFailoverTransport : IMessageTransport, ISendProgressTransport
{
    private const int MaxPendingBytes = 8 * 1024 * 1024;
    private const int MaxPendingMessages = 1024;
    private static readonly TimeSpan ReceiptInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(3);
    private readonly TimeSpan _replayStepTimeout;
    private readonly IMessageTransport _direct;
    private readonly IMessageTransport _relay;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Queue<RentedBuffer> _pending = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _switch = new();
    private readonly Task<bool> _reader;
    private readonly Task<bool> _writer;
    private readonly Task _directCleanup;
    private long _received;
    private long _acknowledged;
    private long _lastProgress;
    private TaskCompletionSource? _room;
    private int _pendingBytes;
    private bool _switching;
    private long _lastSendProgressTick;
    private int _disposed;

    internal DesktopFailoverTransport(IMessageTransport direct, IMessageTransport relay, TimeProvider? time = null, TimeSpan? replayStepTimeout = null)
    {
        _direct = direct;
        _relay = relay;
        _time = time ?? TimeProvider.System;
        _replayStepTimeout = replayStepTimeout ?? TimeSpan.FromSeconds(10);
        _reader = ReadReceiptsAsync();
        _writer = SendReceiptsAsync();
        _directCleanup = CloseDirectAfterReplayAsync();
    }

    internal bool IsDirect => !_switch.IsCancellationRequested;
    public long LastSendProgressTick => Volatile.Read(ref _lastSendProgressTick);
    private void RecordSendProgress() => Volatile.Write(ref _lastSendProgressTick, Environment.TickCount64);

    public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (message.Length > MaxPendingBytes) throw new IOException("Desktop record exceeds the replay window.");
        while (true)
        {
            Task? wait;
            lock (_gate)
            {
                if (_switching) break;
                if (_pending.Count < MaxPendingMessages && message.Length <= MaxPendingBytes - _pendingBytes)
                {
                    if (_pending.Count == 0) _lastProgress = _time.GetTimestamp();
                    var copy = RentedBuffer.Rent(message.Length);
                    message.Span.CopyTo(copy.Span);
                    _pending.Enqueue(copy);
                    _pendingBytes += copy.Length;
                    wait = null;
                }
                else
                {
                    // Large, lossless keyframes may exceed the replay budget. Apply backpressure, not a route change.
                    _room ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = _room.Task;
                }
            }
            if (wait is not null)
            {
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            // A failed write may have reached the other end. Only its final receipt can decide whether to resend.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _switch.Token);
            try
            {
                await _direct.SendAsync(message, linked.Token).ConfigureAwait(false);
                RecordSendProgress();
            }
            catch (Exception ex) when (IsDisconnect(ex))
            {
                BeginSwitch();
                cancellationToken.ThrowIfCancellationRequested();
                if (!await _writer.WaitAsync(cancellationToken).ConfigureAwait(false)) throw new IOException("Desktop relay closed.", ex);
            }
            return;
        }
        if (!await _writer.WaitAsync(cancellationToken).ConfigureAwait(false)) throw new IOException("Desktop relay closed.");
        await _relay.SendAsync(message, cancellationToken).ConfigureAwait(false);
        RecordSendProgress();
    }

    public async ValueTask<byte[]?> ReceiveAsync(int maxLength, CancellationToken cancellationToken = default)
    {
        using var buffer = await ReceivePooledAsync(maxLength, cancellationToken).ConfigureAwait(false);
        return buffer.HasValue ? buffer.Span.ToArray() : null;
    }

    public async ValueTask<RentedBuffer> ReceivePooledAsync(int maxLength, CancellationToken cancellationToken = default)
    {
        if (IsDirect)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _switch.Token);
            try
            {
                var buffer = await _direct.ReceivePooledAsync(maxLength, linked.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (buffer.HasValue && !_switching)
                    {
                        _received++;
                        return buffer;
                    }
                }
                buffer.Dispose();
            }
            catch (Exception ex) when (IsDisconnect(ex)) { cancellationToken.ThrowIfCancellationRequested(); }
            BeginSwitch();
        }
        // Reads must resume independently of writes: both sides may have a large tail to flush at the same time.
        if (!await _reader.WaitAsync(cancellationToken).ConfigureAwait(false)) return RentedBuffer.None;
        return await _relay.ReceivePooledAsync(maxLength, cancellationToken).ConfigureAwait(false);
    }

    private void BeginSwitch()
    {
        lock (_gate)
        {
            if (_switching) return;
            _switching = true;
            _room?.TrySetResult();
        }
        _switch.Cancel();
    }

    private async Task<bool> ReadReceiptsAsync()
    {
        try
        {
            while (await _relay.ReceiveAsync(sizeof(long), _stop.Token).ConfigureAwait(false) is { Length: sizeof(long) } receipt)
            {
                var value = BinaryPrimitives.ReadInt64LittleEndian(receipt);
                var count = value < 0 ? ~value : value;
                lock (_gate)
                {
                    if (count < _acknowledged || count - _acknowledged > _pending.Count) break;
                    while (_acknowledged < count)
                    {
                        using var delivered = _pending.Dequeue();
                        _pendingBytes -= delivered.Length;
                        _acknowledged++;
                        _lastProgress = _time.GetTimestamp();
                        RecordSendProgress();
                        _room?.TrySetResult();
                        _room = null;
                    }
                }
                if (value < 0)
                {
                    BeginSwitch();
                    return true;
                }
            }
        }
        catch (Exception ex) when (IsDisconnect(ex)) { /* Relay revocation/closure must also stop the node stream. */ }
        _stop.Cancel();
        BeginSwitch();
        return false;
    }

    private async Task<bool> SendReceiptsAsync()
    {
        try
        {
            var receipt = new byte[sizeof(long)];
            var last = 0L;
            var heartbeat = _time.GetTimestamp();
            using var timer = new PeriodicTimer(ReceiptInterval, _time);
            try
            {
                while (await timer.WaitForNextTickAsync(_switch.Token).ConfigureAwait(false))
                {
                    long received;
                    bool stalled;
                    lock (_gate)
                    {
                        received = _received;
                        stalled = _pending.Count > 0 && _time.GetElapsedTime(_lastProgress) >= StallLimit;
                    }
                    if (stalled) { BeginSwitch(); break; }
                    if (received == last && _time.GetElapsedTime(heartbeat) < TimeSpan.FromSeconds(5)) continue;
                    BinaryPrimitives.WriteInt64LittleEndian(receipt, received);
                    await _relay.SendAsync(receipt, _stop.Token).ConfigureAwait(false);
                    last = received;
                    heartbeat = _time.GetTimestamp();
                }
            }
            catch (OperationCanceledException) when (_switch.IsCancellationRequested) { }

            // The sign bit marks the last control record. Everything afterwards has the unmodified relay framing.
            if (_stop.IsCancellationRequested) return false;
            _stop.CancelAfter(_replayStepTimeout);
            lock (_gate) BinaryPrimitives.WriteInt64LittleEndian(receipt, ~_received);
            await _relay.SendAsync(receipt, _stop.Token).ConfigureAwait(false);
            RecordSendProgress();
            if (!await _reader.ConfigureAwait(false)) return false;
            RecordSendProgress();
            while (_pending.TryDequeue(out var missing))
            {
                // Refresh per replayed record so draining a large multi-megabyte replay window over a slower relay
                // completes as long as writes keep making forward progress.
                _stop.CancelAfter(_replayStepTimeout);
                using (missing) await _relay.SendAsync(missing.Memory, _stop.Token).ConfigureAwait(false);
                RecordSendProgress();
            }
            _stop.CancelAfter(Timeout.InfiniteTimeSpan);
            return true;
        }
        catch (Exception ex) when (IsDisconnect(ex))
        {
            _stop.Cancel();
            BeginSwitch();
            return false;
        }
        finally
        {
            if (_stop.IsCancellationRequested) await _relay.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task CloseDirectAfterReplayAsync()
    {
        // Relay writes need only wait for the ordered replay, not for a failed QUIC stream to drain.
        // Keep ownership of the close task until the desktop session itself is disposed.
        try { await _writer.ConfigureAwait(false); }
        finally { await _direct.DisposeAsync().ConfigureAwait(false); }
    }

    private static bool IsDisconnect(Exception error) => error is IOException or OperationCanceledException or ObjectDisposedException;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _stop.CancelAsync().ConfigureAwait(false);
        BeginSwitch();
        await Task.WhenAll(_reader, _directCleanup).ConfigureAwait(false);
        while (_pending.TryDequeue(out var pending)) pending.Dispose();
        _switch.Dispose();
        _stop.Dispose();
        await _relay.DisposeAsync().ConfigureAwait(false);
    }
}
