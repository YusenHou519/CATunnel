using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace CATunnel.Windows;

// The Linux relay reaches the local proxy through this IPv4-only listener.
internal sealed class FixedEntryGateway : IAsyncDisposable
{
    private const int ConnectionLimit = 64;
    private const int ChallengeLength = 64;
    private const int BufferSize = 16_384;
    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);
    private static readonly byte[] ReservedPrefix = "CATUNNEL-"u8.ToArray();
    private static readonly byte[] HealthPrefix = "CATUNNEL-HEALTH-1 "u8.ToArray();

    private readonly int localPort;
    private readonly byte[] healthKey = RandomNumberGenerator.GetBytes(32);
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim dataSlots = new(ConnectionLimit, ConnectionLimit);
    private readonly object gate = new();
    private readonly Dictionary<Socket, Task> clients = new();
    private readonly Task accepting;
    private volatile bool dataEnabled;
    private Task? stopping;

    public FixedEntryGateway(int localPort)
    {
        if (localPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(localPort));
        this.localPort = localPort;
        listener.ExclusiveAddressUse = true;
        try
        {
            listener.Start(ConnectionLimit);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (Port == localPort)
                throw new InvalidOperationException("固定入口网关不能使用本机代理端口。");
        }
        catch
        {
            listener.Stop();
            lifetime.Dispose();
            dataSlots.Dispose();
            CryptographicOperations.ZeroMemory(healthKey);
            throw;
        }
        accepting = AcceptAsync();
    }

    public int Port { get; }
    public string HealthKey => Convert.ToHexString(healthKey).ToLowerInvariant();

    // The control channel checks the remote bind addresses and activates the lease first.
    public void EnableData() => dataEnabled = true;

    private async Task AcceptAsync()
    {
        var cancellation = lifetime.Token;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var client = await listener.AcceptSocketAsync(cancellation).ConfigureAwait(false);
                lock (gate)
                {
                    // One slot remains available for the helper's health probe at full data capacity.
                    if (cancellation.IsCancellationRequested || clients.Count >= ConnectionLimit + 1)
                    {
                        client.Dispose();
                        continue;
                    }

                    var task = ServeAsync(client, cancellation);
                    clients.Add(client, task);
                    _ = task.ContinueWith(_ =>
                    {
                        lock (gate)
                            clients.Remove(client);
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
        catch (Exception error) when (cancellation.IsCancellationRequested &&
            error is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(Socket client, CancellationToken cancellation)
    {
        using (client)
        {
            try
            {
                using var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                setup.CancelAfter(SetupTimeout);
                var greeting = new byte[HealthPrefix.Length + ChallengeLength + 1];
                for (var i = 0; i < ReservedPrefix.Length; i++)
                {
                    if (await client.ReceiveAsync(greeting.AsMemory(i, 1), SocketFlags.None, setup.Token)
                            .ConfigureAwait(false) == 0)
                        return;
                    if (greeting[i] != ReservedPrefix[i])
                    {
                        // Preserve all bytes consumed while distinguishing ordinary proxy traffic.
                        await ServeDataAsync(client, greeting.AsMemory(0, i + 1), cancellation).ConfigureAwait(false);
                        return;
                    }
                }

                var received = ReservedPrefix.Length;
                while (received < greeting.Length)
                {
                    var count = await client.ReceiveAsync(greeting.AsMemory(received), SocketFlags.None, setup.Token)
                        .ConfigureAwait(false);
                    if (count == 0)
                        return;
                    var newline = greeting.AsSpan(received, count).IndexOf((byte)'\n');
                    if (newline >= 0 && received + newline != greeting.Length - 1)
                        return;
                    received += count;
                }

                if (greeting[^1] != '\n' || !greeting.AsSpan().StartsWith(HealthPrefix) ||
                    !IsLowercaseHex(greeting.AsSpan(HealthPrefix.Length, ChallengeLength)))
                    return;

                // Prove that the proxy is accepting TCP, then authenticate the exact ASCII challenge.
                using var upstream = await ConnectProxyAsync(cancellation).ConfigureAwait(false);
                var digest = HMACSHA256.HashData(healthKey, greeting.AsSpan(HealthPrefix.Length, ChallengeLength));
                var proof = Encoding.ASCII.GetBytes("CATUNNEL-HEALTH-1 " + Convert.ToHexString(digest).ToLowerInvariant() + "\n");
                using var proofTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                proofTimeout.CancelAfter(SetupTimeout);
                await SendAllAsync(client, proof, proofTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // The remote relay surfaces failures. Proxy payloads and proof material stay out of logs.
            }
        }
    }

    private async Task ServeDataAsync(Socket client, ReadOnlyMemory<byte> prefix, CancellationToken cancellation)
    {
        if (!dataEnabled || !dataSlots.Wait(0))
            return;
        try
        {
            using var upstream = await ConnectProxyAsync(cancellation).ConfigureAwait(false);
            using var transfer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            transfer.CancelAfter(SetupTimeout);
            await SendAllAsync(upstream, prefix, transfer.Token).ConfigureAwait(false);
            transfer.CancelAfter(IdleTimeout);
            await Task.WhenAll(PumpAsync(client, upstream, transfer), PumpAsync(upstream, client, transfer))
                .ConfigureAwait(false);
        }
        finally { dataSlots.Release(); }
    }

    private async Task<Socket> ConnectProxyAsync(CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(SetupTimeout);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, localPort, timeout.Token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task PumpAsync(Socket source, Socket target, CancellationTokenSource transfer)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                var received = await source.ReceiveAsync(buffer.AsMemory(0, BufferSize), SocketFlags.None, transfer.Token)
                    .ConfigureAwait(false);
                if (received == 0)
                {
                    // Preserve the reverse direction when a client half-closes its request.
                    target.Shutdown(SocketShutdown.Send);
                    return;
                }
                transfer.CancelAfter(IdleTimeout);
                await SendAllAsync(target, buffer.AsMemory(0, received), transfer.Token).ConfigureAwait(false);
                transfer.CancelAfter(IdleTimeout);
            }
        }
        catch
        {
            transfer.Cancel();
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static async Task SendAllAsync(Socket socket, ReadOnlyMemory<byte> data, CancellationToken cancellation)
    {
        while (!data.IsEmpty)
        {
            var sent = await socket.SendAsync(data, SocketFlags.None, cancellation).ConfigureAwait(false);
            if (sent == 0)
                throw new SocketException((int)SocketError.ConnectionReset);
            data = data[sent..];
        }
    }

    private static bool IsLowercaseHex(ReadOnlySpan<byte> value)
    {
        foreach (var character in value)
            if (character is not (>= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f'))
                return false;
        return true;
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
            return new ValueTask(stopping ??= StopAsync());
    }

    private async Task StopAsync()
    {
        lifetime.Cancel();
        listener.Stop();
        try { await accepting.ConfigureAwait(false); }
        finally
        {
            Task[] pending;
            lock (gate)
                pending = clients.Values.ToArray();
            try { await Task.WhenAll(pending).ConfigureAwait(false); }
            finally
            {
                dataSlots.Dispose();
                lifetime.Dispose();
                CryptographicOperations.ZeroMemory(healthKey);
            }
        }
    }
}
