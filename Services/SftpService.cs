using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Renci.SshNet;
using Renci.SshNet.Sftp;
using ScarpaConnectionManager.Models;

namespace ScarpaConnectionManager.Services;

/// <summary>Thin SSH.NET wrapper backing the built-in dual-pane SFTP browser.</summary>
public sealed class SftpService : IDisposable
{
    private SftpClient? _client;
    private volatile bool _isDisposing = false;

    public bool IsConnected
    {
        get
        {
            if (_isDisposing) return false;
            try { return _client?.IsConnected == true; }
            catch { return false; }
        }
    }

    public void Connect(ServerConfig cfg, string? password, Microsoft.UI.Dispatching.DispatcherQueue dispatcher, Microsoft.UI.Xaml.XamlRoot xamlRoot)
    {
        if (string.IsNullOrWhiteSpace(cfg.Host))
            throw new ArgumentException("Host address is required.", nameof(cfg));

        string host = cfg.Host.Trim();
        int port = cfg.Port > 0 ? cfg.Port : 22;

        // Clean up any prior client instance before connecting
        try { _client?.Dispose(); } catch { }
        _client = null;
        _isDisposing = false;

        ConnectionInfo info;
        if (cfg.AuthMethod == "key_file" && !string.IsNullOrWhiteSpace(cfg.KeyFile))
        {
            var keyFile = string.IsNullOrEmpty(password)
                ? new PrivateKeyFile(cfg.KeyFile)
                : new PrivateKeyFile(cfg.KeyFile, password);
            info = new ConnectionInfo(host, port, cfg.User, new PrivateKeyAuthenticationMethod(cfg.User, keyFile));
        }
        else
        {
            var passAuth = new PasswordAuthenticationMethod(cfg.User, password ?? "");
            var kbdAuth = new KeyboardInteractiveAuthenticationMethod(cfg.User);
            kbdAuth.AuthenticationPrompt += (sender, e) =>
            {
                foreach (var prompt in e.Prompts) prompt.Response = password ?? "";
            };

            info = new ConnectionInfo(host, port, cfg.User, passAuth, kbdAuth);
        }

        var client = new SftpClient(info)
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15)
        };

        client.HostKeyReceived += (sender, e) =>
        {
            KnownHostsValidator.HandleHostKey(e, host, dispatcher, xamlRoot);
        };

        try
        {
            client.Connect();

            if (_isDisposing)
            {
                try { if (client.IsConnected) client.Disconnect(); } catch { }
                try { client.Dispose(); } catch { }
                return;
            }

            _client = client;
        }
        catch
        {
            try { client.Dispose(); } catch { }
            throw;
        }
    }

    public string WorkingDirectory
    {
        get
        {
            try { return _client?.WorkingDirectory ?? "/"; }
            catch { return "/"; }
        }
    }

    private SftpClient GetActiveClient()
    {
        if (_isDisposing) throw new OperationCanceledException();
        return _client ?? throw new InvalidOperationException("Not connected");
    }

    public IEnumerable<ISftpFile> List(string path)
    {
        var client = GetActiveClient();
        return client.ListDirectory(path).Where(f => f.Name != ".");
    }

    public void CreateDirectory(string remote)
    {
        var client = GetActiveClient();
        try
        {
            client.CreateDirectory(remote);
        }
        catch (Renci.SshNet.Common.SftpException ex)
        {
            throw new InvalidOperationException($"Could not create folder. It may already exist or you lack permissions. (Server: {ex.Message})", ex);
        }
    }

    public void Rename(string from, string to)
    {
        var client = GetActiveClient();
        client.RenameFile(from, to);
    }

    public void Delete(string remote, bool isDirectory, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var client = GetActiveClient();

        if (!isDirectory)
        {
            client.DeleteFile(remote);
            return;
        }

        foreach (var entry in client.ListDirectory(remote))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_isDisposing) throw new OperationCanceledException();
            if (entry.Name is "." or "..") continue;

            // Treat symlinks to directories as files so they are unlinked rather than traversed
            bool recurseAsDirectory = entry.IsDirectory && !entry.IsSymbolicLink;
            Delete(entry.FullName, recurseAsDirectory, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        client.DeleteDirectory(remote);
    }

    public void Dispose()
    {
        _isDisposing = true;
        var client = _client;
        _client = null;

        try { if (client?.IsConnected == true) client.Disconnect(); } catch { }
        try { client?.Dispose(); } catch { }
    }

    public void Download(string remote, string local, Action<ulong>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var client = _client;
        if (client == null || _isDisposing) return;

        try
        {
            using var fs = new CancellableStream(File.Create(local), cancellationToken);
            client.DownloadFile(remote, fs, progress);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            try { if (_isDisposing || !client.IsConnected) return; } catch { return; }
            throw;
        }
    }

    public void Upload(string local, string remote, Action<ulong>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var client = _client;
        if (client == null || _isDisposing) return;

        try
        {
            using var fs = new CancellableStream(File.OpenRead(local), cancellationToken);
            client.UploadFile(fs, remote, true, progress);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            try { if (_isDisposing || !client.IsConnected) return; } catch { return; }
            throw;
        }
    }

    public void ResumeDownload(string remotePath, string localPath, long localSize, Action<ulong>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var client = _client;
        if (client == null || _isDisposing) return;

        try
        {
            using var localStream = new FileStream(localPath, FileMode.Append, FileAccess.Write);
            using var remoteStream = client.OpenRead(remotePath);
            remoteStream.Seek(Math.Max(0, localSize), SeekOrigin.Begin);

            byte[] buffer = new byte[81920];
            int read;
            ulong totalRead = 0;

            while ((read = remoteStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                localStream.Write(buffer, 0, read);
                totalRead += (ulong)read;
                progress?.Invoke(totalRead);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            try { if (_isDisposing || !client.IsConnected) return; } catch { return; }
            throw;
        }
    }

    public void ResumeUpload(string localPath, string remotePath, long remoteSize, Action<ulong>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var client = _client;
        if (client == null || _isDisposing) return;

        try
        {
            using var localStream = new FileStream(localPath, FileMode.Open, FileAccess.Read);
            localStream.Seek(Math.Max(0, remoteSize), SeekOrigin.Begin);

            using var remoteStream = client.Open(remotePath, FileMode.Append, FileAccess.Write);

            byte[] buffer = new byte[81920];
            int read;
            ulong totalRead = 0;

            while ((read = localStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                remoteStream.Write(buffer, 0, read);
                totalRead += (ulong)read;
                progress?.Invoke(totalRead);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            try { if (_isDisposing || !client.IsConnected) return; } catch { return; }
            throw;
        }
    }

    private sealed class CancellableStream : Stream
    {
        private readonly Stream _inner;
        private readonly CancellationToken _token;

        public CancellableStream(Stream inner, CancellationToken token)
        {
            _inner = inner;
            _token = token;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_token.IsCancellationRequested) return 0;
            return _inner.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            if (_token.IsCancellationRequested) return 0;
            return _inner.Read(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _token.ThrowIfCancellationRequested();
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _token.ThrowIfCancellationRequested();
            _inner.Write(buffer);
        }

        public override void Flush() => _inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}