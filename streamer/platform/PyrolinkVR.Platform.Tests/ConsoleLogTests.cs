using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

/// <summary>
/// The streamer's stage timings used to go to the console only, so they were lost when the
/// window closed and every performance round was diagnosed from the headset's half of the
/// picture. These run serialised because they redirect the process-wide console.
/// </summary>
[Collection("Console")]
public class ConsoleLogTests
{
    private static string LogPath(string name) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PyrolinkVR", "logs", name);

    [Fact]
    public void Start_MirrorsOutputToTheLogFile()
    {
        var name = $"test-mirror-{Guid.NewGuid():N}.log";
        var path = LogPath(name);
        try
        {
            var original = Console.Out;
            using (ConsoleLog.Start(name))
            {
                Assert.NotSame(original, Console.Out);
                Console.WriteLine("stage-line game 1.0 driver 2.0 enc 3.0");
            }

            Assert.Same(original, Console.Out);
            var text = File.ReadAllText(path);
            Assert.Contains("stage-line game 1.0 driver 2.0 enc 3.0", text);
            Assert.Contains("PyrolinkVR streamer start", text);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Start_KeepsThePreviousRunAsBackup()
    {
        // A crash on startup must not destroy the evidence of the run before it.
        var stem = $"test-backup-{Guid.NewGuid():N}";
        var name = stem + ".log";
        var path = LogPath(name);
        var backup = LogPath(stem + ".1.log");
        try
        {
            using (ConsoleLog.Start(name))
                Console.WriteLine("first run");
            using (ConsoleLog.Start(name))
                Console.WriteLine("second run");

            Assert.Contains("first run", File.ReadAllText(backup));
            Assert.Contains("second run", File.ReadAllText(path));
            Assert.DoesNotContain("first run", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(backup)) File.Delete(backup);
        }
    }

    [Fact]
    public void Dispose_RestoresTheConsoleEvenAfterNestedUse()
    {
        var original = Console.Out;
        var name = $"test-restore-{Guid.NewGuid():N}.log";
        var path = LogPath(name);
        try
        {
            using (ConsoleLog.Start(name))
            {
                Console.WriteLine("captured");
            }
            Assert.Same(original, Console.Out);
            // Disposing twice must not throw or leave the writer installed.
            var session = ConsoleLog.Start(name);
            session.Dispose();
            session.Dispose();
            Assert.Same(original, Console.Out);
        }
        finally
        {
            Console.SetOut(original);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void StartFileOnly_WritesToTheLogWithoutTouchingTheConsole()
    {
        // A tray or service run has no console. Writing to one there is not just useless:
        // a redirected parent would still receive output the user never asked for.
        var name = $"test-fileonly-{Guid.NewGuid():N}.log";
        var path = LogPath(name);
        try
        {
            var original = Console.Out;
            using (var session = ConsoleLog.StartFileOnly(name))
            {
                Assert.Equal(path, session.Path);
                Console.WriteLine("tray-only stage line");
            }

            Assert.Same(original, Console.Out);
            Assert.Contains("tray-only stage line", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void StartFileOnly_ReportsThePathItWrote()
    {
        // The tray menu offers "open log", so the path has to be known without guessing.
        var name = $"test-path-{Guid.NewGuid():N}.log";
        var path = LogPath(name);
        try
        {
            using var session = ConsoleLog.StartFileOnly(name);
            Assert.NotNull(session.Path);
            Assert.True(File.Exists(session.Path));
            Assert.Equal(path, session.Path);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void WritesWallClockTimestampAndRollsOverAtMaxBytes()
    {
        var stem = $"test-rollover-{Guid.NewGuid():N}";
        var name = stem + ".log";
        var path = LogPath(name);
        var backup = LogPath(stem + ".1.log");
        try
        {
            using (ConsoleLog.StartFileOnly(name, maxBytes: 512))
            {
                for (var i = 0; i < 12; i++)
                    Console.WriteLine($"line-{i:00} 0123456789abcdef0123456789abcdef");
            }

            Assert.True(File.Exists(backup), "Expected rollover to move overflowed log to .1.log");
            var currentText = File.ReadAllText(path);
            var backupText = File.ReadAllText(backup);
            Assert.Contains("PyrolinkVR streamer rollover", currentText);
            Assert.Matches(@"\[\d{2}:\d{2}:\d{2}\.\d{3}\] line-11", currentText);
            Assert.Matches(@"\[\d{2}:\d{2}:\d{2}\.\d{3}\] line-00", backupText);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(backup)) File.Delete(backup);
        }
    }
}

[CollectionDefinition("Console", DisableParallelization = true)]
public class ConsoleCollection { }