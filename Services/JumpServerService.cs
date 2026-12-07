using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Renci.SshNet;
using Renci.SshNet.Common;
using ScarpaConnectionManager.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ScarpaConnectionManager.Services;

public class JumpTunnel : IDisposable
{
    private int _disposed;
    private volatile string? _lastForwardError;

    public int HopIndex { get; }
    public string HopHost { get; }
    public string ForwardToHost { get; }
    public int ForwardToPort { get; }
    public SshClient JumpClient { get; }
    public ForwardedPortLocal ForwardedPort { get; }
    public string LocalHost { get; }
    public uint LocalPort => ForwardedPort.BoundPort;
    public string? LastForwardError => _lastForwardError;
    public bool IsHealthy => Volatile.Read(ref _disposed) == 0
                             && JumpClient.IsConnected
                             && ForwardedPort.IsStarted;

    public JumpTunnel(
        int hopIndex,
        string hopHost,
        string forwardToHost,
        int forwardToPort,
        SshClient jumpClient,
        ForwardedPortLocal forwardedPort,
        string localHost)
    {
        HopIndex = hopIndex;
        HopHost = hopHost;
        ForwardToHost = forwardToHost;
        ForwardToPort = forwardToPort;
        JumpClient = jumpClient;
        ForwardedPort = forwardedPort;
        LocalHost = localHost;
    }

    internal void RecordForwardException(Exception ex)
    {
        string typeName = ex.GetType().Name;
        string msg = ex.InnerException?.Message ?? ex.Message;
        _lastForwardError = $"{typeName}: {msg}";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            if (ForwardedPort != null)
            {
                if (ForwardedPort.IsStarted)
                    ForwardedPort.Stop();
                ForwardedPort.Dispose();
            }
        }
        catch { /* Failsafe cleanup */ }

        try
        {
            if (JumpClient != null)
            {
                if (JumpClient.IsConnected)
                    JumpClient.Disconnect();
                JumpClient.Dispose();
            }
        }
        catch { /* Failsafe cleanup */ }
    }
}

public sealed class JumpTunnelChain : IDisposable
{
    private readonly IReadOnlyList<JumpTunnel> _tunnels;
    private int _disposed;

    public string LocalHost => _tunnels[^1].LocalHost;
    public uint LocalPort => _tunnels[^1].LocalPort;
    public string FinalTargetHost { get; }
    public int FinalTargetPort { get; }
    public bool IsHealthy => Volatile.Read(ref _disposed) == 0 && _tunnels.All(t => t.IsHealthy);
    public string? LastForwardError => _tunnels
        .Select(t => t.LastForwardError)
        .LastOrDefault(err => !string.IsNullOrWhiteSpace(err));

    public JumpTunnelChain(IReadOnlyList<JumpTunnel> tunnels, string finalTargetHost, int finalTargetPort)
    {
        if (tunnels == null || tunnels.Count == 0)
            throw new ArgumentException("At least one tunnel is required.", nameof(tunnels));

        _tunnels = tunnels;
        FinalTargetHost = finalTargetHost;
        FinalTargetPort = finalTargetPort;
    }

    public string DiagnoseLastHop()
    {
        var sb = new StringBuilder();
        foreach (var t in _tunnels)
        {
            sb.AppendLine($"  Hop #{t.HopIndex} ({t.HopHost} -> {t.ForwardToHost}:{t.ForwardToPort}): Connected={t.JumpClient.IsConnected}, ForwardStarted={t.ForwardedPort.IsStarted}, Bound={t.LocalHost}:{t.LocalPort}, LastErr={t.LastForwardError ?? "none"}");
        }

        // 1. Test reading the banner through Hop #2's local forwarded port WITHOUT sending a client banner first
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            var connectTask = tcp.ConnectAsync(LocalHost, (int)LocalPort);
            if (connectTask.Wait(TimeSpan.FromSeconds(3)))
            {
                var stream = tcp.GetStream();
                stream.ReadTimeout = 3000;
                var buf = new byte[64];
                int n = stream.Read(buf, 0, buf.Length);
                if (n > 0)
                    sb.AppendLine($"  Local tunnel socket ({LocalHost}:{LocalPort}) -> RECEIVED {n}B: {Encoding.ASCII.GetString(buf, 0, n).Trim()}");
                else
                    sb.AppendLine($"  Local tunnel socket ({LocalHost}:{LocalPort}) -> EOF (0 bytes received before close)");
            }
            else
            {
                sb.AppendLine($"  Local tunnel socket ({LocalHost}:{LocalPort}) -> Connect timeout");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  Local tunnel socket ({LocalHost}:{LocalPort}) -> Exception: {ex.InnerException?.Message ?? ex.Message}");
        }

        // 2. Test direct TCP + check sshd forwarding config from Hop #2
        var lastHop = _tunnels[^1];
        if (lastHop.JumpClient.IsConnected)
        {
            try
            {
                string safeHost = FinalTargetHost.Replace("'", "'\\''");
                int safePort = FinalTargetPort;
                string probeCmd = $"sh -c 'timeout 4 bash -c \"exec 3<>/dev/tcp/{safeHost}/{safePort} && IFS= read -r -t 3 -n 64 line <&3 && printf \\\"BANNER:%s\\\" \\\"\\$line\\\" || printf \\\"EMPTY_EOF\\\"\" 2>&1; printf \" | sshd_cfg:\"; grep -hiE \"AllowTcpForwarding|PermitOpen|DisableForwarding\" /etc/ssh/sshd_config /etc/ssh/sshd_config.d/* 2>/dev/null | tr \"\\n\" \";\"'";

                using var cmd = lastHop.JumpClient.CreateCommand(probeCmd);
                cmd.CommandTimeout = TimeSpan.FromSeconds(6);
                string output = cmd.Execute().Trim();
                sb.AppendLine($"  Hop #{lastHop.HopIndex} probe to {FinalTargetHost}:{FinalTargetPort} -> {output}");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  Hop #{lastHop.HopIndex} probe failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Tear down innermost tunnel first, outermost jump client last
        for (int i = _tunnels.Count - 1; i >= 0; i--)
        {
            _tunnels[i].Dispose();
        }
    }
}

public static class JumpServerService
{
    private static void EmitTrace(Action<string>? traceLog, string message)
    {
        string stamped = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
        Debug.WriteLine($"[JumpServerService] {stamped}");
        traceLog?.Invoke(stamped);
    }

    public static List<ServerConfig> ResolveJumpChain(ServerConfig target, IEnumerable<ServerConfig> allServers)
    {
        var chain = new List<ServerConfig>();

        // 1. Ordered inline JumpHosts list from the Network & Routing tab
        if (target.JumpHosts != null && target.JumpHosts.Count > 0)
        {
            foreach (var inlineJump in target.JumpHosts)
            {
                if (string.IsNullOrWhiteSpace(inlineJump.Host))
                    continue;

                chain.Add(new ServerConfig
                {
                    Name = $"JumpHost-{inlineJump.Host}",
                    Host = inlineJump.Host.Trim(),
                    Port = inlineJump.Port > 0 ? inlineJump.Port : 22,
                    Username = inlineJump.User,
                    Password = inlineJump.Password
                });
            }

            if (chain.Count > 0)
            {
                Debug.WriteLine($"[JumpServerService] Resolved {chain.Count} inline jump host(s).");
                return chain;
            }
        }

        // 2. Fallback: referenced JumpServerId chain in allServers (with cycle & self-loop protection)
        var serverList = allServers.ToList();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(target.Id)) visited.Add(target.Id);
        if (!string.IsNullOrWhiteSpace(target.Name)) visited.Add(target.Name);

        var currentId = target.JumpServerId;

        while (!string.IsNullOrWhiteSpace(currentId) && visited.Add(currentId))
        {
            var match = serverList.FirstOrDefault(s =>
                (!string.IsNullOrWhiteSpace(s.Id) && string.Equals(s.Id, currentId, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(s.Name) && string.Equals(s.Name, currentId, StringComparison.OrdinalIgnoreCase)));

            if (match == null)
                break;

            if (!string.IsNullOrWhiteSpace(match.Id)) visited.Add(match.Id);
            if (!string.IsNullOrWhiteSpace(match.Name)) visited.Add(match.Name);

            // Outermost jump server goes first in the chain
            chain.Insert(0, match);
            currentId = match.JumpServerId;
        }

        return chain;
    }

    // Kept for backwards compatibility (e.g., RDP single-hop checks)
    public static ServerConfig? ResolveJumpServer(ServerConfig target, IEnumerable<ServerConfig> allServers)
    {
        return ResolveJumpChain(target, allServers).FirstOrDefault();
    }

    public static async Task<(ServerConfig TargetConfig, IDisposable? Tunnel, string? ErrorMessage)> TryPrepareConnectionAsync(
        ServerConfig cfg,
        IEnumerable<ServerConfig> allServers,
        Func<ServerConfig, string, string?>? promptCallback = null,
        CancellationToken cancellationToken = default,
        DispatcherQueue? dispatcher = null,
        XamlRoot? xamlRoot = null,
        Action<string>? traceLog = null)
    {
        EmitTrace(traceLog, $"Preparing connection for '{cfg.Name}' -> target '{cfg.Host}:{(cfg.Port > 0 ? cfg.Port : 22)}' (User='{cfg.User}', Auth='{cfg.AuthMethod}')");

        if (string.IsNullOrWhiteSpace(cfg.Host))
            return (cfg, null, "Target host address is required.");

        var jumpChain = ResolveJumpChain(cfg, allServers);
        if (jumpChain.Count == 0)
        {
            EmitTrace(traceLog, "No jump hosts configured; connecting directly.");
            return (cfg, null, null);
        }

        EmitTrace(traceLog, $"Resolved {jumpChain.Count} jump hop(s): {string.Join(" -> ", jumpChain.Select(h => $"{h.Username}@{h.Host}:{h.Port}"))} -> {cfg.Host.Trim()}:{(cfg.Port > 0 ? cfg.Port : 22)}");

        int targetPort = cfg.Port > 0 ? cfg.Port : 22;
        var (tunnelChain, error) = await TryEstablishTunnelChainAsync(
            jumpChain,
            cfg.Host.Trim(),
            targetPort,
            promptCallback,
            cancellationToken,
            dispatcher,
            xamlRoot,
            traceLog);

        if (tunnelChain == null || !string.IsNullOrEmpty(error))
        {
            return (cfg, null, error ?? "Failed to establish jump tunnel.");
        }

        var targetConfig = cfg.Clone();
        targetConfig.Host = tunnelChain.LocalHost;
        targetConfig.Port = (int)tunnelChain.LocalPort;

        // Clear jump data on the clone without mutating cfg.JumpHosts if Clone() is shallow
        targetConfig.JumpServerId = null;
        if (targetConfig.JumpHosts != null)
        {
            if (ReferenceEquals(targetConfig.JumpHosts, cfg.JumpHosts))
                targetConfig.JumpHosts = new();
            else
                targetConfig.JumpHosts.Clear();
        }

        EmitTrace(traceLog, $"Tunnel chain ready. Redirecting final SSH client to {targetConfig.Host}:{targetConfig.Port}");

        return (targetConfig, tunnelChain, null);
    }

    public static async Task<(ServerConfig TargetConfig, IDisposable? Tunnel)> PrepareConnectionAsync(
        ServerConfig cfg,
        IEnumerable<ServerConfig> allServers,
        Func<ServerConfig, string, string?>? promptCallback = null,
        DispatcherQueue? dispatcher = null,
        XamlRoot? xamlRoot = null)
    {
        var (targetConfig, tunnel, error) = await TryPrepareConnectionAsync(
            cfg,
            allServers,
            promptCallback,
            CancellationToken.None,
            dispatcher,
            xamlRoot);

        if (!string.IsNullOrEmpty(error))
            throw new InvalidOperationException(error);

        return (targetConfig, tunnel);
    }

    public static async Task<(JumpTunnelChain? Chain, string? ErrorMessage)> TryEstablishTunnelChainAsync(
        IReadOnlyList<ServerConfig> jumpChain,
        string finalTargetHost,
        int finalTargetPort,
        Func<ServerConfig, string, string?>? promptCallback = null,
        CancellationToken cancellationToken = default,
        DispatcherQueue? dispatcher = null,
        XamlRoot? xamlRoot = null,
        Action<string>? traceLog = null)
    {
        if (jumpChain == null || jumpChain.Count == 0)
            return (null, "Jump chain cannot be empty.");

        if (string.IsNullOrWhiteSpace(finalTargetHost))
            return (null, "Target host address cannot be empty.");

        var established = new List<JumpTunnel>();

        string connectHost = jumpChain[0].Host.Trim();
        int connectPort = jumpChain[0].Port > 0 ? jumpChain[0].Port : 22;

        for (int i = 0; i < jumpChain.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                DisposeAll(established);
                return (null, "Connection cancelled.");
            }

            var hop = jumpChain[i];
            if (string.IsNullOrWhiteSpace(hop.Host))
            {
                DisposeAll(established);
                return (null, $"Jump host #{i + 1} has an empty host address.");
            }

            bool isLastHop = i == jumpChain.Count - 1;
            string forwardToHost = isLastHop ? finalTargetHost.Trim() : jumpChain[i + 1].Host.Trim();
            int forwardToPort = isLastHop
                ? finalTargetPort
                : (jumpChain[i + 1].Port > 0 ? jumpChain[i + 1].Port : 22);

            EmitTrace(traceLog, $"Hop #{i + 1}/{jumpChain.Count}: connecting to {hop.Username}@{hop.Host} via {connectHost}:{connectPort}, forwarding to {forwardToHost}:{forwardToPort}...");

            var (tunnel, error) = await EstablishSingleHopAsync(
                hop,
                connectHost,
                connectPort,
                forwardToHost,
                forwardToPort,
                hopNumber: i + 1,
                jumpPassword: null,
                promptCallback: promptCallback,
                cancellationToken: cancellationToken,
                dispatcher: dispatcher,
                xamlRoot: xamlRoot,
                traceLog: traceLog);

            if (tunnel == null || !string.IsNullOrEmpty(error))
            {
                string? upstreamForwardErr = established
                    .Select(t => t.LastForwardError)
                    .LastOrDefault(err => !string.IsNullOrWhiteSpace(err));

                DisposeAll(established);

                string detailedError = !string.IsNullOrWhiteSpace(upstreamForwardErr)
                    ? $"{error} (Jump tunnel forward error: {upstreamForwardErr})"
                    : (error ?? $"Jump host #{i + 1} ({hop.Host}) failed.");

                EmitTrace(traceLog, $"Hop #{i + 1} failed: {detailedError}");
                return (null, detailedError);
            }

            established.Add(tunnel);

            // Route the next hop (or final target) through this hop's local forwarded port
            connectHost = tunnel.LocalHost;
            connectPort = (int)tunnel.LocalPort;
        }

        return (new JumpTunnelChain(established, finalTargetHost.Trim(), finalTargetPort), null);
    }

    public static async Task<JumpTunnel> EstablishTunnelAsync(
        ServerConfig jumpServer,
        string targetHost,
        int targetPort,
        string? jumpPassword = null,
        Func<ServerConfig, string, string?>? promptCallback = null,
        DispatcherQueue? dispatcher = null,
        XamlRoot? xamlRoot = null)
    {
        int connectPort = jumpServer.Port > 0 ? jumpServer.Port : 22;
        var (tunnel, error) = await EstablishSingleHopAsync(
            jumpServer,
            jumpServer.Host.Trim(),
            connectPort,
            targetHost.Trim(),
            targetPort,
            hopNumber: 1,
            jumpPassword: jumpPassword,
            promptCallback: promptCallback,
            cancellationToken: CancellationToken.None,
            dispatcher: dispatcher,
            xamlRoot: xamlRoot);

        if (tunnel == null || !string.IsNullOrEmpty(error))
            throw new InvalidOperationException(error ?? $"Jump host {jumpServer.Host} failed.");

        return tunnel;
    }

    private static void DisposeAll(List<JumpTunnel> tunnels)
    {
        for (int i = tunnels.Count - 1; i >= 0; i--)
        {
            tunnels[i].Dispose();
        }
    }

    private static async Task<(JumpTunnel? Tunnel, string? Error)> EstablishSingleHopAsync(
        ServerConfig hop,
        string connectHost,
        int connectPort,
        string forwardToHost,
        int forwardToPort,
        int hopNumber,
        string? jumpPassword,
        Func<ServerConfig, string, string?>? promptCallback,
        CancellationToken cancellationToken = default,
        DispatcherQueue? dispatcher = null,
        XamlRoot? xamlRoot = null,
        Action<string>? traceLog = null)
    {
        return await Task.Run<(JumpTunnel? Tunnel, string? Error)>(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                return (null, "Connection cancelled.");

            string username = string.IsNullOrWhiteSpace(hop.Username) ? "root" : hop.Username;
            string? plainPassword = jumpPassword ?? hop.Password?.ToPlainString();

            ConnectionInfo connectionInfo;
            try
            {
                connectionInfo = BuildHopConnectionInfo(
                    hop,
                    connectHost,
                    connectPort,
                    username,
                    plainPassword,
                    promptCallback);
            }
            catch (Exception ex)
            {
                return (null, $"Jump host #{hopNumber} ({username}@{hop.Host}) auth setup failed: {ex.Message}");
            }

            var client = new SshClient(connectionInfo)
            {
                KeepAliveInterval = TimeSpan.FromSeconds(15)
            };

            if (dispatcher != null && xamlRoot != null)
            {
                client.HostKeyReceived += (_, e) =>
                {
                    KnownHostsValidator.HandleHostKey(e, hop.Host, dispatcher, xamlRoot);
                };
            }

            using var cancelReg = cancellationToken.Register(() =>
            {
                try { if (client.IsConnected) client.Disconnect(); } catch { }
                try { client.Dispose(); } catch { }
            });

            try
            {
                client.Connect();
            }
            catch (Exception ex)
            {
                try { client.Dispose(); } catch { }
                string reason = cancellationToken.IsCancellationRequested
                    ? "Connection cancelled."
                    : $"Jump host #{hopNumber} ({username}@{hop.Host}) failed: {ex.Message}";
                return (null, reason);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                try { client.Dispose(); } catch { }
                return (null, "Connection cancelled.");
            }

            ForwardedPortLocal? localPort = null;
            try
            {
                localPort = new ForwardedPortLocal("127.0.0.1", 0, forwardToHost, (uint)forwardToPort);
                var tunnel = new JumpTunnel(hopNumber, hop.Host, forwardToHost, forwardToPort, client, localPort, "127.0.0.1");

                client.ErrorOccurred += (_, e) =>
                {
                    tunnel.RecordForwardException(e.Exception);
                    EmitTrace(traceLog, $"Hop #{hopNumber} SshClient.ErrorOccurred: {e.Exception.GetType().Name}: {e.Exception.Message}");
                };

                localPort.RequestReceived += (_, e) =>
                {
                    EmitTrace(traceLog, $"Hop #{hopNumber} tunnel accepted local connection from {e.OriginatorHost}:{e.OriginatorPort} -> opening channel to {forwardToHost}:{forwardToPort}");
                };

                localPort.Exception += (_, e) =>
                {
                    tunnel.RecordForwardException(e.Exception);
                    EmitTrace(traceLog, $"Hop #{hopNumber} ForwardedPortLocal.Exception: {e.Exception.GetType().Name}: {e.Exception.Message}");
                };

                client.AddForwardedPort(localPort);
                localPort.Start();

                if (!client.IsConnected || !localPort.IsStarted || localPort.BoundPort == 0)
                {
                    tunnel.Dispose();
                    return (null, $"Jump host #{hopNumber} ({username}@{hop.Host}) failed to start port forwarding.");
                }

                EmitTrace(traceLog, $"Hop #{hopNumber} connected (Server='{client.ConnectionInfo.ServerVersion}') and bound 127.0.0.1:{localPort.BoundPort} -> {forwardToHost}:{forwardToPort}");

                return (tunnel, null);
            }
            catch (Exception ex)
            {
                try { localPort?.Dispose(); } catch { }
                try { client.Dispose(); } catch { }
                return (null, $"Jump host #{hopNumber} ({username}@{hop.Host}) port forward failed: {ex.Message}");
            }
        }, cancellationToken);
    }

    private static ConnectionInfo BuildHopConnectionInfo(
        ServerConfig hop,
        string connectHost,
        int connectPort,
        string username,
        string? plainPassword,
        Func<ServerConfig, string, string?>? promptCallback)
    {
        var authMethods = new List<AuthenticationMethod>();

        // 1. Private key authentication (if configured on this hop)
        if (!string.IsNullOrEmpty(hop.KeyPath) && File.Exists(hop.KeyPath))
        {
            var plainPassphrase = hop.KeyPassphrase?.ToPlainString();
            var keyFile = string.IsNullOrEmpty(plainPassphrase)
                ? new PrivateKeyFile(hop.KeyPath)
                : new PrivateKeyFile(hop.KeyPath, plainPassphrase);
            authMethods.Add(new PrivateKeyAuthenticationMethod(username, keyFile));
        }

        // 2. Standard password authentication (if this hop has a password)
        if (!string.IsNullOrEmpty(plainPassword))
        {
            authMethods.Add(new PasswordAuthenticationMethod(username, plainPassword));
        }

        // 3. Keyboard-interactive (PAM / 2FA) authentication
        var kbdAuth = new KeyboardInteractiveAuthenticationMethod(username);
        kbdAuth.AuthenticationPrompt += (_, e) =>
        {
            foreach (AuthenticationPrompt prompt in e.Prompts)
            {
                bool isPasswordPrompt = string.IsNullOrWhiteSpace(prompt.Request) ||
                                        prompt.Request.Contains("password", StringComparison.OrdinalIgnoreCase);

                if (isPasswordPrompt && !string.IsNullOrEmpty(plainPassword))
                {
                    prompt.Response = plainPassword;
                }
                else if (promptCallback != null)
                {
                    prompt.Response = promptCallback(hop, prompt.Request) ?? string.Empty;
                }
                else if (!string.IsNullOrEmpty(plainPassword))
                {
                    prompt.Response = plainPassword;
                }
            }
        };
        authMethods.Add(kbdAuth);

        return new ConnectionInfo(connectHost, connectPort, username, authMethods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }
}