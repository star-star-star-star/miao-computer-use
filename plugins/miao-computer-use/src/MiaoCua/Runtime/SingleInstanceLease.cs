using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace MiaoCua.Runtime;

/// <summary>
/// Cross-process single-active lease backed by an exclusively opened file.
/// The operating system releases the file handle automatically if the process exits.
/// </summary>
public sealed class SingleInstanceLease : IDisposable
{
    private const string LockFileName = "lease.lock";
    private const string InfoFileName = "lease.json";

    private readonly object _gate = new();
    private readonly string _lockPath;
    private readonly string _infoPath;
    private FileStream? _stream;
    private DateTimeOffset? _acquiredAtUtc;
    private bool _disposed;

    public SingleInstanceLease(string? leaseDirectory = null)
    {
        var directory = string.IsNullOrWhiteSpace(leaseDirectory)
            ? ResolveDefaultDirectory()
            : leaseDirectory;
        Directory.CreateDirectory(directory);
        _lockPath = Path.Combine(directory, LockFileName);
        _infoPath = Path.Combine(directory, InfoFileName);
    }

    public bool IsHeldByCurrentProcess
    {
        get
        {
            lock (_gate)
            {
                return _stream is not null;
            }
        }
    }

    public bool TryAcquire(out string? ownerSummary)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_stream is not null)
            {
                ownerSummary = $"pid={Environment.ProcessId}";
                return true;
            }

            FileStream candidate;
            try
            {
                candidate = new FileStream(
                    _lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }
            catch (IOException exception) when (IsLockContention(exception))
            {
                ownerSummary = ReadOwnerSummary();
                return false;
            }
            catch (IOException exception)
            {
                throw new McpToolException(
                    $"Unable to open lease file '{_lockPath}': {exception.Message}",
                    "lease_io_error",
                    exception);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new McpToolException(
                    $"Lease file '{_lockPath}' is not writable by the current user: {exception.Message}",
                    "lease_io_error",
                    exception);
            }

            try
            {
                var acquiredAt = DateTimeOffset.UtcNow;
                var payload = EncodePayload(acquiredAt);
                candidate.SetLength(0);
                candidate.Write(payload, 0, payload.Length);
                candidate.Flush(flushToDisk: true);

                _stream = candidate;
                _acquiredAtUtc = acquiredAt;
                TryWriteInfo(payload);
                ownerSummary = $"pid={Environment.ProcessId}";
                return true;
            }
            catch (IOException exception)
            {
                candidate.Dispose();
                throw new McpToolException(
                    $"Unable to initialize lease file '{_lockPath}': {exception.Message}",
                    "lease_io_error",
                    exception);
            }
            catch (UnauthorizedAccessException exception)
            {
                candidate.Dispose();
                throw new McpToolException(
                    $"Lease file '{_lockPath}' is not writable by the current user: {exception.Message}",
                    "lease_io_error",
                    exception);
            }
        }
    }

    public JsonObject GetStatus()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_stream is not null)
            {
                return new JsonObject
                {
                    ["active"] = true,
                    ["held_by_this_process"] = true,
                    ["owner"] = new JsonObject
                    {
                        ["pid"] = Environment.ProcessId,
                        ["acquired_at_utc"] = _acquiredAtUtc?.ToString("O", CultureInfo.InvariantCulture),
                        ["version"] = AssemblyVersion(),
                    },
                };
            }

            var probe = ProbeActiveOwner();
            return new JsonObject
            {
                ["active"] = probe.Active,
                ["held_by_this_process"] = false,
                ["owner"] = probe.Owner,
            };
        }
    }

    public bool Release()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_stream is null)
            {
                return false;
            }

            var stream = _stream;
            _stream = null;
            _acquiredAtUtc = null;
            // Delete metadata while this process still owns the exclusive lock,
            // so a newly elected holder cannot have its metadata removed by us.
            DeleteInfoIfOwnedByCurrentProcess();
            stream.Dispose();
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_stream is not null)
            {
                var stream = _stream;
                _stream = null;
                _acquiredAtUtc = null;
                DeleteInfoIfOwnedByCurrentProcess();
                stream.Dispose();
            }

            _disposed = true;
        }
    }

    private byte[] EncodePayload(DateTimeOffset acquiredAt)
    {
        var payload = new JsonObject
        {
            ["pid"] = Environment.ProcessId,
            ["acquired_at_utc"] = acquiredAt.ToString("O", CultureInfo.InvariantCulture),
            ["version"] = AssemblyVersion(),
        };
        return Encoding.UTF8.GetBytes(payload.ToJsonString(JsonDefaults.Compact));
    }

    private (bool Active, JsonObject? Owner) ProbeActiveOwner()
    {
        if (!File.Exists(_lockPath))
        {
            return (false, null);
        }

        try
        {
            using var probe = new FileStream(
                _lockPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None);
            return (false, null);
        }
        catch (IOException exception) when (IsLockContention(exception))
        {
            return (true, TryReadInfoFile());
        }
        catch (IOException)
        {
            return (false, null);
        }
        catch (UnauthorizedAccessException)
        {
            return (false, null);
        }
    }

    private static bool IsLockContention(IOException exception)
    {
        var code = exception.HResult & 0xFFFF;
        return code is 32 or 33;
    }

    private string? ReadOwnerSummary()
    {
        var owner = TryReadInfoFile();
        if (owner is null)
        {
            return "another Miao Computer Use process";
        }

        var pid = owner["pid"]?.ToString();
        var acquiredAt = owner["acquired_at_utc"]?.ToString();
        if (string.IsNullOrWhiteSpace(pid))
        {
            return "another Miao Computer Use process";
        }

        return string.IsNullOrWhiteSpace(acquiredAt)
            ? $"pid={pid}"
            : $"pid={pid}, acquired_at={acquiredAt}";
    }

    private JsonObject? TryReadInfoFile()
    {
        try
        {
            if (!File.Exists(_infoPath))
            {
                return null;
            }

            return JsonNode.Parse(File.ReadAllText(_infoPath)) as JsonObject;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private void TryWriteInfo(byte[] payload)
    {
        try
        {
            File.WriteAllBytes(_infoPath, payload);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void DeleteInfoIfOwnedByCurrentProcess()
    {
        var owner = TryReadInfoFile();
        if (owner is null ||
            !string.Equals(owner["pid"]?.ToString(), Environment.ProcessId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            File.Delete(_infoPath);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(SingleInstanceLease));
        }
    }

    private static string ResolveDefaultDirectory()
    {
        var cuaHome = Environment.GetEnvironmentVariable("MIAO_CUA_HOME");
        if (!string.IsNullOrWhiteSpace(cuaHome))
        {
            return Path.Combine(cuaHome.Trim(), "lease");
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return Path.Combine(localAppData, "MiaoComputerUse", "lease");
        }

        return Path.Combine(AppContext.BaseDirectory, "lease");
    }

    private static string AssemblyVersion() =>
        typeof(SingleInstanceLease).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
