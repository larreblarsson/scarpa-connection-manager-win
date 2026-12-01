using Renci.SshNet;
using Renci.SshNet.Common;
using ScarpaConnectionManager.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ScarpaConnectionManager.Services;

public class JumpTunnel : IDisposable
{
    public SshClient JumpClient { get; }
    public ForwardedPortLocal ForwardedPort { get; }
    public string LocalHost { get; }
    public uint LocalPort => ForwardedPort.BoundPort;

    public JumpTunnel(SshClient jumpClient, ForwardedPortLocal forwardedPort, string localHost)
    {
        JumpClient = jumpClient;
        ForwardedPort = forwardedPort;
        LocalHost = localHost;
    }

    public void Dispose()
    {
        try
        {
            if (ForwardedPort != null && ForwardedPort.IsStarted)
                ForwardedPort.Stop();

            if (JumpClient != null && JumpClient.IsConnected)
                JumpClient.Disconnect();

            JumpClient?.Dispose();
        }
        catch { /* Failsafe cleanup */ }
    }
}

public sealed class JumpTunnelChain : IDisposable
{
    private readonly IReadOnlyList<JumpTunnel> _tunnels;

    public string LocalHost => _tunnels[^1].LocalHost;
    public uint LocalPort => _tunnels[^1].LocalPort;

    public JumpTunnelChain(IReadOnlyList<JumpTunnel> tunnels)
    {
        if (tunnels == null || tunnels.Count == 0)
            throw new ArgumentException("At least one tunnel is required.", nameof(tunnels));

        _tunnels = tunnels;
    }

    public void Dispose()
    {
        // Tear down innermost tunnel first, outermost jump client last
        for (int i = _tunnels.Count - 1; i >= 0; i--)
        {
            _tunnels[i].Dispose();
        }
    }
}

public static class JumpServerService
{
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
                    Host = inlineJump.Host,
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

        // 2. Fallback: referenced JumpServerId chain in allServers (with cycle protection)
        var serverList = allServers.ToList();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var currentId = target.JumpServerId;

        while (!string.IsNullOrWhiteSpace(currentId) && visited.Add(currentId))
        {
            var match = serverList.FirstOrDefault(s =>
                string.Equals(s.Id, currentId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.Name, currentId, StringComparison.OrdinalIgnoreCase));

            if (match == null)
                break;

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
        CancellationToken cancellationToken = default)
    {
        Debug.WriteLine($"[JumpServerService] TryPrepareConnectionAsync called for server: '{cfg.Name}' ({cfg.Host})");

        var jumpChain = ResolveJumpChain(cfg, allServers);
        if (jumpChain.Count == 0)
        {
            Debug.WriteLine($"[JumpServerService] No jump host configured for '{cfg.Name}'. Connecting directly.");
            return (cfg, null, null);
        }

        int targetPort = cfg.Port > 0 ? cfg.Port : 22;
        var (tunnelChain, error) = await TryEstablishTunnelChainAsync(
            jumpChain,
            cfg.Host,
            targetPort,
            promptCallback,
            cancellationToken);

        if (tunnelChain == null || !string.IsNullOrEmpty(error))
        {
            return (cfg, null, error ?? "Failed to establish jump tunnel.");
        }

        var targetConfig = cfg.Clone();
        targetConfig.Host = tunnelChain.LocalHost;
        targetConfig.Port = (int)tunnelChain.LocalPort;

        // Clear jump data on the clone so TerminalControl does not attempt a second tunnel
        targetConfig.JumpServerId = null;
        targetConfig.JumpHosts?.Clear();

        Debug.WriteLine($"[JumpServerService] Target redirected through {jumpChain.Count} hop(s) to {targetConfig.Host}:{targetConfig.Port}");

        return (targetConfig, tunnelChain, null);
    }

    public static async Task<(ServerConfig TargetConfig, IDisposable? Tunnel)> PrepareConnectionAsync(
        ServerConfig cfg,
        IEnumerable<ServerConfig> allServers,
        Func<ServerConfig, string, string?>? promptCallback = null)
    {
        var (targetConfig, tunnel, error) = await TryPrepareConnectionAsync(cfg, allServers, promptCallback);
        if (!string.IsNullOrEmpty(error))
            throw new InvalidOperationException(error);

        return (targetConfig, tunnel);
    }

    public static async Task<(JumpTunnelChain? Chain, string? ErrorMessage)> TryEstablishTunnelChainAsync(
        IReadOnlyList<ServerConfig> jumpChain,
        string finalTargetHost,
        int finalTargetPort,
        Func<ServerConfig, string, string?>? promptCallback = null,
        CancellationToken cancellationToken = default)
    {
        if (jumpChain == null || jumpChain.Count == 0)
            return (null, "Jump chain cannot be empty.");

        var established = new List<JumpTunnel>();

        string connectHost = jumpChain[0].Host;
        int connectPort = jumpChain[0].Port > 0 ? jumpChain[0].Port : 22;

        for (int i = 0; i < jumpChain.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                DisposeAll(established);
                return (null, "Connection cancelled.");
            }

            var hop = jumpChain[i];
            bool isLastHop = i == jumpChain.Count - 1;

            string forwardToHost = isLastHop ? finalTargetHost : jumpChain[i + 1].Host;
            int forwardToPort = isLastHop
                ? finalTargetPort
                : (jumpChain[i + 1].Port > 0 ? jumpChain[i + 1].Port : 22);

            Debug.WriteLine($"[JumpServerService] Hop {i + 1}/{jumpChain.Count}: connecting to {hop.Username}@{hop.Host} via {connectHost}:{connectPort} -> forwarding to {forwardToHost}:{forwardToPort}");

            var (tunnel, error) = await EstablishSingleHopAsync(
                hop,
                connectHost,
                connectPort,
                forwardToHost,
                forwardToPort,
                hopNumber: i + 1,
                jumpPassword: null,
                promptCallback: promptCallback,
                cancellationToken: cancellationToken);

            if (tunnel == null || !string.IsNullOrEmpty(error))
            {
                DisposeAll(established);
                return (null, error ?? $"Jump host #{i + 1} ({hop.Host}) failed.");
            }

            established.Add(tunnel);

            // Route the next hop (or final target) through this hop's local forwarded port
            connectHost = tunnel.LocalHost;
            connectPort = (int)tunnel.LocalPort;
        }

        return (new JumpTunnelChain(established), null);
    }

    public static async Task<JumpTunnel> EstablishTunnelAsync(
        ServerConfig jumpServer,
        string targetHost,
        int targetPort,
        string? jumpPassword = null,
        Func<ServerConfig, string, string?>? promptCallback = null)
    {
        int connectPort = jumpServer.Port > 0 ? jumpServer.Port : 22;
        var (tunnel, error) = await EstablishSingleHopAsync(
            jumpServer,
            jumpServer.Host,
            connectPort,
            targetHost,
            targetPort,
            hopNumber: 1,
            jumpPassword: jumpPassword,
            promptCallback: promptCallback);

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
        CancellationToken cancellationToken = default)
    {
        return await Task.Run<(JumpTunnel? Tunnel, string? Error)>(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                return (null, "Connection cancelled.");

            string username = string.IsNullOrWhiteSpace(hop.Username) ? "root" : hop.Username;
            string? plainPassword = jumpPassword ?? hop.Password?.ToPlainString();

            var connectionInfo = BuildHopConnectionInfo(
                hop,
                connectHost,
                connectPort,
                username,
                plainPassword,
                promptCallback);

            var client = new SshClient(connectionInfo);
            using var cancelReg = cancellationToken.Register(() =>
            {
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

            try
            {
                var localPort = new ForwardedPortLocal("127.0.0.1", 0, forwardToHost, (uint)forwardToPort);

                localPort.Exception += (_, e) =>
                {
                    Debug.WriteLine($"[JumpTunnel #{hopNumber} ERROR] {e.Exception.Message}");
                };

                client.AddForwardedPort(localPort);
                localPort.Start();

                Debug.WriteLine($"[JumpServerService] Hop #{hopNumber} tunnel active on 127.0.0.1:{localPort.BoundPort} -> {forwardToHost}:{forwardToPort}");

                return (new JumpTunnel(client, localPort, "127.0.0.1"), null);
            }
            catch (Exception ex)
            {
                try { client.Dispose(); } catch { }
                return (null, $"Jump host #{hopNumber} ({username}@{hop.Host}) port forward failed: {ex.Message}");
            }
        });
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

        // 3. Keyboard-interactive (PAM) authentication — required when sshd disables PasswordAuthentication
        var kbdAuth = new KeyboardInteractiveAuthenticationMethod(username);
        kbdAuth.AuthenticationPrompt += (_, e) =>
        {
            foreach (AuthenticationPrompt prompt in e.Prompts)
            {
                if (!string.IsNullOrEmpty(plainPassword))
                {
                    prompt.Response = plainPassword;
                }
                else if (promptCallback != null)
                {
                    prompt.Response = promptCallback(hop, prompt.Request) ?? string.Empty;
                }
            }
        };
        authMethods.Add(kbdAuth);

        return new ConnectionInfo(connectHost, connectPort, username, authMethods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
    }
}