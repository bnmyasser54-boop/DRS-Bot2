using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace OasisManager.App.Services;

public sealed class LogEntry
{
    public DateTime Timestamp { get; init; }
    public string Level { get; init; } = "INFO";
    public string Message { get; init; } = "";
    public string Time => Timestamp.ToString("HH:mm:ss");
    public string FullTime => Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff");
}

/// <summary>
/// Operational Manager log. Writes to %LOCALAPPDATA%\OasisManager\logs\manager.log with a
/// bounded in-memory ring for the Logs page. Never log tokens or credentials here.
/// </summary>
public sealed class LogService
{
    private const int MaxEntries = 1500;
    private const int MaxFileBytes = 2 * 1024 * 1024;
    private static readonly Regex LinePattern = new(
        @"^\[(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(?:\.\d+)?)\] \[(?<lvl>[A-Z]+)\] (?<msg>.*)$",
        RegexOptions.Compiled);

    private readonly object _gate = new();
    private readonly Action<Action> _ui;
    private readonly string _filePath;

    public ObservableCollection<LogEntry> Entries { get; } = new();

    public LogService(Action<Action> ui, string filePath = null)
    {
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _filePath = filePath ?? AppPaths.ManagerLogFile;
        SeedFromFile();
    }

    public void Info(string message) => Add("INFO", message);
    public void Warn(string message) => Add("WARN", message);
    public void Error(string message) => Add("ERROR", message);

    public void Add(string level, string message)
    {
        var entry = new LogEntry
        {
            Timestamp = DateTime.Now,
            Level = string.IsNullOrWhiteSpace(level) ? "INFO" : level,
            Message = (message ?? string.Empty).Replace("\r", " ").Replace("\n", " "),
        };

        lock (_gate)
        {
            try
            {
                AppPaths.EnsureDirectory(Path.GetDirectoryName(_filePath));
                if (File.Exists(_filePath) && new FileInfo(_filePath).Length > MaxFileBytes)
                    File.Move(_filePath, _filePath + ".old", true);

                var line = $"[{entry.FullTime}] [{entry.Level}] {entry.Message}{Environment.NewLine}";
                File.AppendAllText(_filePath, line, Encoding.UTF8);
            }
            catch
            {
                // Logging must never crash the Manager.
            }
        }

        _ui(() =>
        {
            Entries.Add(entry);
            while (Entries.Count > MaxEntries)
                Entries.RemoveAt(0);
        });
    }

    private void SeedFromFile()
    {
        try
        {
            if (!File.Exists(_filePath))
                return;

            var lines = ReadTailLines(_filePath, 250);
            foreach (var line in lines)
            {
                var match = LinePattern.Match(line);
                if (match.Success && DateTime.TryParse(match.Groups["ts"].Value, out var ts))
                {
                    Entries.Add(new LogEntry
                    {
                        Timestamp = ts,
                        Level = match.Groups["lvl"].Value,
                        Message = match.Groups["msg"].Value,
                    });
                }
                else if (!string.IsNullOrWhiteSpace(line))
                {
                    Entries.Add(new LogEntry { Timestamp = DateTime.MinValue, Level = "LOG", Message = line });
                }
            }
        }
        catch
        {
            // Seeding is best-effort.
        }
    }

    public static List<string> ReadTailLines(string path, int maxLines)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return result;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = Math.Max(0, stream.Length - 600 * 1024);
        stream.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        if (start > 0)
            reader.ReadLine(); // discard partial first line
        var queue = new Queue<string>(maxLines + 1);
        while (reader.ReadLine() is { } line)
        {
            queue.Enqueue(line);
            if (queue.Count > maxLines)
                queue.Dequeue();
        }

        result.AddRange(queue);
        return result;
    }
}
