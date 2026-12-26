using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
#if WINDOWS
using System.Windows.Media;
using System.Windows.Media.Imaging;
#else
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ImageSource = Avalonia.Media.IImage;
#endif
using Sesame.Services;

namespace Sesame.Services.Mii;

/// <summary>
/// Client for the optional FFL-Testing native renderer. The renderer stays in
/// its own process because FFL is C++/OpenGL and is not part of the WPF app.
/// </summary>
public sealed class FflRenderer : IDisposable
{
    private const int RequestSize = 155;
    private const int MinimumRecordSize = MiiFormatSwitch.RecordSize;
    private const int MaximumRecordSize = MiiFormatWii.RecordSize;
    private const int ResourceTypeHigh = 1;
    private const int ShaderTypeSwitch = 1;
    private const int ResponseFormatTgaBgraFlipY = 2;
    private const int Resolution = 256;
    private readonly SemaphoreSlim _renderLock = new(1, 1);
    private static readonly ConcurrentDictionary<int, WeakReference<FflRenderer>> ActiveRenderers = new();
    private static int _nextInstanceId;
    private readonly int _instanceId = Interlocked.Increment(ref _nextInstanceId);
    private Process? _process;
    private int _port;
    private string? _processResource;
    private bool _disposed;

    public FflRenderer() => ActiveRenderers[_instanceId] = new WeakReference<FflRenderer>(this);

    public string? LastError { get; private set; }

    public static void SaveResourcePath(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("FFL resource file was not found.", path);
        var saved = AppDataPaths.Combine("mii-ffl-resource.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        File.WriteAllText(saved, Path.GetFullPath(path));
        AppDataPaths.RestrictFile(saved);
    }

    public async Task<ImageSource?> RenderAsync(byte[] edenRecord, CancellationToken cancellationToken = default,
        int resolution = Resolution)
    {
        if (_disposed || (edenRecord.Length != MinimumRecordSize && edenRecord.Length != MaximumRecordSize))
        {
            LastError = _disposed ? "FFL renderer is disposed." : "Unsupported Mii record size.";
            return null;
        }

        // File discovery must not run on WPF's dispatcher. In particular, never
        // recursively scan a synced Assets folder while the user is editing a Mii.
        var paths = await Task.Run(() => (Helper: FindHelper(), Resource: FindResource()),
            cancellationToken).ConfigureAwait(false);
        var helper = paths.Helper;
        var resource = paths.Resource;
        if (helper is null)
        {
            LastError = "FFL renderer helper is missing from the Renderer folder.";
            return null;
        }
        if (resource is null)
        {
            LastError = "FFLResHigh.dat is missing from the Renderer folder.";
            return null;
        }

        await _renderLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var port = await EnsureProcessAsync(helper, resource, cancellationToken).ConfigureAwait(false);
            if (port is null) return null;

            try
            {
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                var image = await SendRequestAsync(port.Value, edenRecord, requestTimeout.Token, resolution).ConfigureAwait(false);
                LastError = null;
                return image;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancelling a superseded preview must not kill the shared
                // renderer. The next preview can reuse its warm OpenGL state.
                throw;
            }
            catch (OperationCanceledException)
            {
                LastError = "FFL renderer timed out while producing the preview.";
                StopProcess();
                return null;
            }
            catch (Exception ex)
            {
                LastError = "FFL render request failed: " + ex.Message;
                StopProcess();
                return null;
            }
        }
        finally { _renderLock.Release(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ActiveRenderers.TryRemove(_instanceId, out _);
        StopProcess();
        // Do not dispose the semaphore here. A render request can be unwinding
        // on a worker thread while WPF is closing; it still needs to release
        // the lock safely after its socket/process has been stopped.
    }

    /// <summary>
    /// Stops every renderer owned by the current SESAME process. This is also
    /// used by the self-updater because Environment.Exit does not reliably run
    /// the normal WPF Application.Exit path first.
    /// </summary>
    public static void ShutdownAll()
    {
        foreach (var pair in ActiveRenderers.ToArray())
        {
            if (pair.Value.TryGetTarget(out var renderer)) renderer.Dispose();
            else ActiveRenderers.TryRemove(pair.Key, out _);
        }
    }

    private async Task<int?> EnsureProcessAsync(string helper, string resource, CancellationToken cancellationToken)
    {
        if (_process is { HasExited: false } &&
            string.Equals(_processResource, resource, StringComparison.OrdinalIgnoreCase))
            return _port;

        StopProcess();
        var port = FindFreePort();
        var start = new ProcessStartInfo
        {
            FileName = helper,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(helper) ?? AppContext.BaseDirectory
        };
        if (OperatingSystem.IsLinux())
        {
            // Game Mode may inject an overlay into child OpenGL processes.
            start.Environment.Remove("LD_PRELOAD");
        }
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add(port.ToString());
        start.ArgumentList.Add("--resource-high");
        start.ArgumentList.Add(resource);

        try
        {
            // Older Deck updaters extracted regular files without their executable bits.
            // Repair only the bundled helper so an in-app upgrade can show previews immediately.
            if (OperatingSystem.IsLinux() && !File.GetAttributes(helper).HasFlag(FileAttributes.ReparsePoint))
            {
                var mode = File.GetUnixFileMode(helper);
                if (!mode.HasFlag(UnixFileMode.UserExecute))
                    File.SetUnixFileMode(helper, mode | UnixFileMode.UserExecute);
            }
            _process = Process.Start(start);
            if (_process is null)
            {
                LastError = "FFL renderer process could not be started.";
                return null;
            }
            _processResource = resource;
            _port = port;
            var ready = await WaitForPortAsync(port, _process, cancellationToken).ConfigureAwait(false);
            if (!ready)
            {
                LastError = _process.HasExited
                    ? $"FFL renderer exited during startup (code {_process.ExitCode}). Check Renderer runtime files."
                    : "FFL renderer did not open its local port within 15 seconds.";
                StopProcess();
                return null;
            }
            return port;
        }
        catch (OperationCanceledException)
        {
            StopProcess();
            throw;
        }
        catch (Exception ex)
        {
            LastError = "FFL renderer startup failed: " + ex.Message;
            StopProcess();
            return null;
        }
    }

    private static async Task<ImageSource?> SendRequestAsync(int port, byte[] record,
        CancellationToken cancellationToken, int resolution)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);
        using var stream = client.GetStream();
        var request = BuildRequest(record, resolution);
        await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        var header = new byte[18];
        await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false);
        var width = BitConverter.ToUInt16(header, 12);
        var height = BitConverter.ToUInt16(header, 14);
        var bitsPerPixel = header[16];
        if (width is 0 or > 2048 || height is 0 or > 2048 || bitsPerPixel != 32)
            return null;

        var pixels = new byte[checked(width * height * 4)];
        await ReadExactlyAsync(stream, pixels, cancellationToken).ConfigureAwait(false);
        // The FFL helper returns the NNAS/TGA row order (bottom row first).
        // BitmapSource expects the first row to be the visual top row.
        FlipRows(pixels, width, height);
#if WINDOWS
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null,
            pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
#else
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Unpremul, handle.AddrOfPinnedObject(),
                new PixelSize(width, height), new Vector(96, 96), width * 4);
        }
        finally { handle.Free(); }
#endif
    }

    private static void FlipRows(byte[] pixels, int width, int height)
    {
        var rowSize = checked(width * 4);
        var row = new byte[rowSize];
        for (var y = 0; y < height / 2; y++)
        {
            var opposite = height - y - 1;
            Buffer.BlockCopy(pixels, y * rowSize, row, 0, rowSize);
            Buffer.BlockCopy(pixels, opposite * rowSize, pixels, y * rowSize, rowSize);
            Buffer.BlockCopy(row, 0, pixels, opposite * rowSize, rowSize);
        }
    }

    private static byte[] BuildRequest(byte[] record, int resolution)
    {
        if (record.Length != MinimumRecordSize && record.Length != MaximumRecordSize)
            throw new InvalidDataException("FFL renderer received an unsupported Mii record size.");
        using var stream = new MemoryStream(RequestSize);
        using var writer = new BinaryWriter(stream);
        writer.Write(record);
        writer.Write(new byte[96 - record.Length]);
        writer.Write((ushort)record.Length);
        writer.Write((byte)1); // normal model
        writer.Write((byte)ResponseFormatTgaBgraFlipY);
        resolution = Math.Clamp(resolution, 64, Resolution);
        writer.Write((ushort)resolution);
        writer.Write((short)-256); // FFL texture resolution + mipmaps
        writer.Write((byte)0); // face + body
        writer.Write((sbyte)ResourceTypeHigh);
        writer.Write((byte)ShaderTypeSwitch);
        writer.Write((byte)0); // normal expression
        writer.Write(new byte[12]); // expression flags
        writer.Write(new byte[12]); // camera and model rotation
        writer.Write(new byte[] { 232, 244, 246, 255 });
        writer.Write((byte)0); // AA method
        writer.Write((byte)0); // all draw stages
        writer.Write(true); // verify the converted FFL CharInfo
        writer.Write(false); // record is core data; no CRC16 check here
        writer.Write(true); // lighting
        writer.Write((sbyte)-1); // default clothes colour
        writer.Write((sbyte)-1); // default pants colour
        writer.Write((sbyte)-1); // default body for shader
        writer.Write((sbyte)-1); // no headwear
        writer.Write((sbyte)-1);
        writer.Write((byte)1); // one instance
        writer.Write((byte)0);
        writer.Write(new byte[6]); // default light direction
        writer.Write((byte)0); // no split render
        var bytes = stream.ToArray();
        if (bytes.Length != RequestSize)
            throw new InvalidDataException($"FFL request was {bytes.Length} bytes; expected {RequestSize}.");
        return bytes;
    }

    private static async Task ReadExactlyAsync(NetworkStream stream, byte[] buffer,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("FFL renderer closed the response socket.");
            offset += read;
        }
    }

    private static async Task<bool> WaitForPortAsync(int port, Process process,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && !process.HasExited)
        {
            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (SocketException) { await Task.Delay(100, cancellationToken).ConfigureAwait(false); }
        }
        return false;
    }

    private static int FindFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string? FindHelper()
    {
        var executable = OperatingSystem.IsWindows() ? "ffl_testing_2.exe" : "ffl_testing_2";
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Renderer", executable),
            Path.Combine(AppContext.BaseDirectory, executable)
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? FindResource()
    {
        var candidates = new List<string>();
        var environment = Environment.GetEnvironmentVariable("SESAME_FFL_RES_HIGH");
        if (!string.IsNullOrWhiteSpace(environment)) candidates.Add(environment);
        var saved = AppDataPaths.Combine("mii-ffl-resource.txt");
        try
        {
            if (File.Exists(saved)) candidates.Add(File.ReadAllText(saved).Trim());
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var names = new[] { "FFLResHigh.dat", "AFLResHigh_2_3.dat" };
        var basePath = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(basePath, "Renderer", "FFLResHigh.dat"));
        foreach (var name in names) candidates.Add(Path.Combine(basePath, name));
        // Development builds may place the resource beside the app, but do not
        // search arbitrary ancestor/OneDrive trees. Release packages always put
        // it in Renderer, and a missing package should fail quickly and clearly.
        foreach (var ancestor in Ancestors(basePath, 3))
            foreach (var name in names)
                candidates.Add(Path.Combine(ancestor, name));
        return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
    }

    private static IEnumerable<string> Ancestors(string path, int max)
    {
        var current = new DirectoryInfo(path);
        for (var i = 0; current is not null && i < max; i++, current = current.Parent)
            yield return current.FullName;
    }

    private void StopProcess()
    {
        var process = _process;
        _process = null;
        _processResource = null;
        _port = 0;
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
        catch { }
        finally { process.Dispose(); }
    }
}
