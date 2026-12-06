using System;
using System.IO;
using System.Text;

public sealed class TerminalLogger : IDisposable
{
    private readonly string _filePath;
    private readonly bool _includeTimestamps;
    private readonly object _lock = new();
    private readonly StreamWriter _writer;
    private bool _atLineStart = true;
    private bool _disposed;

    public string FilePath => _filePath;

    public TerminalLogger(string folderPath, string sessionName, bool append, bool includeTimestamps)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            throw new ArgumentException("Log folder path is required.", nameof(folderPath));

        _includeTimestamps = includeTimestamps;

        Directory.CreateDirectory(folderPath);

        string safeName = SanitizeFileName(sessionName);
        _filePath = Path.Combine(folderPath, $"{safeName}_log.txt");

        bool needsLeadingNewline = append && FileNeedsLeadingNewline(_filePath);

        var stream = new FileStream(
            _filePath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite);

        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };

        if (needsLeadingNewline)
        {
            _writer.WriteLine();
        }
    }

    public void LogOutput(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        lock (_lock)
        {
            if (_disposed) return;

            string output = _includeTimestamps
                ? FormatWithTimestamps(text)
                : text;

            _writer.Write(output);
        }
    }

    private string FormatWithTimestamps(string text)
    {
        var sb = new StringBuilder(text.Length + 32);
        string? stamp = null;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (_atLineStart && c != '\r' && c != '\n')
            {
                stamp ??= $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] ";
                sb.Append(stamp);
                _atLineStart = false;
            }

            sb.Append(c);

            if (c == '\n')
            {
                _atLineStart = true;
            }
        }

        return sb.ToString();
    }

    private static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Session";

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        string sanitized = sb.ToString().Trim().TrimEnd('.');
        return string.IsNullOrEmpty(sanitized) ? "Session" : sanitized;
    }

    private static bool FileNeedsLeadingNewline(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var info = new FileInfo(path);
            if (info.Length == 0) return false;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(-1, SeekOrigin.End);
            return fs.ReadByte() != '\n';
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            try { _writer.Flush(); } catch { }
            try { _writer.Dispose(); } catch { }
        }
    }
}