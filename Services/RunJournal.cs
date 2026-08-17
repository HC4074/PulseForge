using PulseForge.Models;
using System.IO;
using System.Text.Json;

namespace PulseForge.Services;

internal static class RunJournal
{
    private static readonly object Gate = new();
    private static readonly string DirectoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PulseForge");
    private static readonly string FilePath = Path.Combine(DirectoryPath, "last-run.json");

    public static void Begin(StressSettings settings) => Write(new JournalEntry(
        true, DateTimeOffset.Now, null, "PREPARING", settings.Profile.ToString(), settings.Simd.ToString(),
        settings.WorkerCount, settings.MemoryMiB));

    public static void MarkPhase(string phase)
    {
        var current = Read();
        if (current is not null) Write(current with { Phase = phase });
    }

    public static void Complete(RunState result)
    {
        var current = Read();
        if (current is not null) Write(current with { InProgress = false, Result = result.ToString() });
    }

    public static JournalEntry? ReadInterrupted()
    {
        var entry = Read();
        return entry is { InProgress: true } ? entry : null;
    }

    private static JournalEntry? Read()
    {
        lock (Gate)
        {
            try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<JournalEntry>(File.ReadAllText(FilePath)) : null; }
            catch { return null; }
        }
    }

    private static void Write(JournalEntry entry)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                var temporary = FilePath + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(entry));
                File.Move(temporary, FilePath, true);
            }
            catch { /* A journal failure must never interrupt a stress run. */ }
        }
    }
}

internal sealed record JournalEntry(bool InProgress, DateTimeOffset Started, string? Result,
    string Phase, string Profile, string Simd, int Workers, int MemoryMiB);
