using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;


namespace Nota;

public class Backend : IDisposable
{
    private readonly Process _process;
    private readonly StreamWriter? _errLog;   // backend stderr -> a log file, so a crash is diagnosable

    public string RepoDir { get; }   // working dir of the backend: the repo in dev, the app folder when packaged; examples/ resolves against it

    public Backend()
    {
        var (python, repo, frozen) = Resolve();
        RepoDir = repo;
        var startInfo = new ProcessStartInfo
        {
            FileName = python,
            Arguments = frozen ? "" : "-m nota.server",
            WorkingDirectory = repo,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        _process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"failed to start: {python}");

        try
        {
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nota", "logs");
            Directory.CreateDirectory(logDir);
            _errLog = new StreamWriter(Path.Combine(logDir, "backend-stderr.log"), append: true) { AutoFlush = true };
        }
        catch { _errLog = null; /* logging is best-effort; never block startup */ }

        _process.ErrorDataReceived += (_, e) =>
        {
            try { if (e.Data != null) _errLog?.WriteLine(e.Data); }
            catch (ObjectDisposedException) { /* late stderr after Stop/Dispose: drop it, never crash the app */ }
        };
        _process.BeginErrorReadLine();
    }

    // A packaged app must not use its own folder as the working dir: relative output paths (sink nodes) would
    // write into the signed bundle, or fail on a read-only (translocated) one. Use ~/Nota instead, seeded with
    // the bundled examples/ (refreshed every launch -- save your own work elsewhere).
    private static string Workspace(string root)
    {
        try
        {
            string ws = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Nota");
            CopyDir(Path.Combine(root, "examples"), Path.Combine(ws, "examples"));
            return ws;
        }
        catch { return root; }   // unwritable home: fall back to the old behaviour
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (string d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }

    private static (string python, string repo, bool Frozen) Resolve()
    {
        // 1. env vars override everything
        string? envPy = Environment.GetEnvironmentVariable("NOTA_PYTHON");
        string? envRepo = Environment.GetEnvironmentVariable("NOTA_REPO");
        if (envPy != null && envRepo != null)
            return (envPy, envRepo, false);

        
        // 2. packaged app: a frozen backend in backend/, with examples/ beside it. The root is next to the
        //    exe (Windows/Linux folder) or in ../Resources (macOS .app keeps code in MacOS, data in Resources)
        string exeName = OperatingSystem.IsWindows() ? "nota-server.exe" : "nota-server";
        foreach (string root in new[] { AppContext.BaseDirectory, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources")) })
        {
            string bundled = Path.Combine(root, "backend", exeName);
            if (File.Exists(bundled))
                return (bundled, Workspace(root), true);
        }

        
        // 3. dev: walk up from the exe dir to find pyproject.toml
        string? repo = envRepo;
        if (repo == null)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "pyproject.toml")))
                {
                    repo = dir.FullName;
                    break;
                }
                dir = dir.Parent;
            }
        }
        if (repo == null)
            throw new InvalidOperationException(
                "cannot find repo (no pyproject.toml above exe dir). Set NOTA_REPO env var.");

        string python = envPy ?? Path.Combine(repo, ".venv",
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "Scripts" : "bin", "python");

        if (!File.Exists(python))
            throw new InvalidOperationException($"python not found at {python}. Set NOTA_PYTHON env var.");

        return (python, repo, false);
    }


    // A crashed backend must not hang the UI on ReadLine forever. If it has already exited, fail
    // loudly; when a timeout is given (the handshake), bound the wait. Long runs pass no timeout.
    public JsonElement Request(string method, object? parameters = null, TimeSpan? timeout = null)
    {
        if (_process.HasExited)
            throw new InvalidOperationException(
                $"backend exited (code {_process.ExitCode}); see ~/.nota/logs/backend-stderr.log");

        string request = JsonSerializer.Serialize(new { id = 1, method, @params = parameters });
        _process.StandardInput.WriteLine(request);
        _process.StandardInput.Flush();

        string? line;
        if (timeout is TimeSpan t)
        {
            var task = Task.Run(() => _process.StandardOutput.ReadLine());
            if (!task.Wait(t))
                throw new TimeoutException(
                    $"backend did not answer within {t.TotalSeconds:0}s; see ~/.nota/logs/backend-stderr.log");
            line = task.Result;
        }
        else
        {
            line = _process.StandardOutput.ReadLine();
        }

        if (line is null)
            throw new InvalidOperationException("backend closed the connection (no response)");
        using var doc = JsonDocument.Parse(line);
        return doc.RootElement.Clone();
    }

    // Stop: a running request can't be interrupted in Python (sync loop; polars ignores SIGINT), so kill it.
    // The blocked ReadLine in Request then returns null and throws.
    public void Kill()
    {
        try { _process.Kill(entireProcessTree: true); }
        catch { /* already gone */ }
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.StandardInput.Close();
                if (!_process.WaitForExit(1000))
                    _process.Kill();
            }
        }
        catch { /* process already gone */ }
        _errLog?.Dispose();
        _process.Dispose();
    }
}
