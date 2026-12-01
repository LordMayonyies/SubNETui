using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Sub.NETUI.Playback;

public sealed class MpvAudioPlayer : IAudioPlayer
{
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<int, PendingCommand> _pendingCommands = new();
    private Process? _process;
    private Stream? _ipcStream;
    private CancellationTokenSource? _readerCancellation;
    private Task? _readerTask;
    private string? _ipcAddress;
    private int _requestId;
    private bool _disposed;

    // Only the IPC reader loop changes these, so they follow mpv's own order of replies and events.
    private long? _currentEntryId;
    private Uri? _currentStreamUri;
    private PreloadedEntry? _preloaded;

    public event EventHandler? TrackEnded;

    public event EventHandler<Uri>? PreloadedTrackStarted;

    public event EventHandler<Uri>? TrackFailed;

    public bool IsPlaying { get; private set; }

    public bool IsPaused { get; private set; }

    public async Task PlayAsync(
        Uri streamUri,
        TimeSpan startPosition = default,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is null || _process.HasExited)
            {
                await StartPlayerAsync(cancellationToken);
            }

            string? options = startPosition > TimeSpan.Zero
                ? $"start={startPosition.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)}"
                : null;
            await SendLoadFileAsync(
                streamUri,
                "replace",
                options,
                response =>
                {
                    _currentEntryId = GetEntryId(response);
                    _currentStreamUri = streamUri;
                    _preloaded = null;
                },
                cancellationToken);
            IsPlaying = true;
            IsPaused = false;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task PreloadAsync(Uri? streamUri, CancellationToken cancellationToken = default)
    {
        if (!IsPlaying || _ipcStream is null)
        {
            return;
        }

        // "playlist-clear" keeps the file that is playing and drops anything queued after it.
        await SendCommandAsync(["playlist-clear"], cancellationToken, _ => _preloaded = null);
        if (streamUri is not null)
        {
            await SendLoadFileAsync(
                streamUri,
                "append",
                null,
                response => _preloaded = GetEntryId(response) is { } entryId ? new PreloadedEntry(entryId, streamUri) : null,
                cancellationToken);
        }
    }

    public async Task TogglePauseAsync(CancellationToken cancellationToken = default)
    {
        if (!IsPlaying)
        {
            return;
        }

        bool newPauseState = !IsPaused;
        await SendCommandAsync(["set_property", "pause", newPauseState], cancellationToken);
        IsPaused = newPauseState;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!IsPlaying)
        {
            return;
        }

        await SendCommandAsync(
            ["stop"],
            cancellationToken,
            _ =>
            {
                _currentEntryId = null;
                _currentStreamUri = null;
                _preloaded = null;
            });
        IsPlaying = false;
        IsPaused = false;
    }

    public async Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        if (!IsPlaying)
        {
            return;
        }

        await SendCommandAsync(
            ["seek", Math.Max(0, position.TotalSeconds), "absolute"],
            cancellationToken);
    }

    public async Task<(TimeSpan? Position, TimeSpan? Duration)> GetProgressAsync(
        CancellationToken cancellationToken = default)
    {
        if (!IsPlaying)
        {
            return (null, null);
        }

        JsonElement position = await SendCommandAsync(["get_property", "time-pos"], cancellationToken);
        JsonElement duration = await SendCommandAsync(["get_property", "duration"], cancellationToken);
        return (ToTimeSpan(position), ToTimeSpan(duration));
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private async Task StartPlayerAsync(CancellationToken cancellationToken)
    {
        string pipeName = $"subnetui-{Environment.ProcessId}-{Guid.NewGuid():N}";
        _ipcAddress = OperatingSystem.IsWindows()
            ? $@"\\.\pipe\{pipeName}"
            : Path.Combine(Path.GetTempPath(), $"{pipeName}.sock");

        var startInfo = new ProcessStartInfo
        {
            FileName = "mpv",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--no-video");
        startInfo.ArgumentList.Add("--idle=yes");
        startInfo.ArgumentList.Add("--force-window=no");
        startInfo.ArgumentList.Add("--terminal=no");
        startInfo.ArgumentList.Add("--demuxer-max-bytes=8MiB");
        startInfo.ArgumentList.Add("--demuxer-max-back-bytes=2MiB");
        startInfo.ArgumentList.Add("--prefetch-playlist=yes");
        startInfo.ArgumentList.Add($"--input-ipc-server={_ipcAddress}");
        if (OperatingSystem.IsMacOS())
        {
            // mpv would otherwise register its own Now Playing entry and take the media keys.
            startInfo.ArgumentList.Add("--input-media-keys=no");
        }

        try
        {
            _process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start mpv.");
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException("mpv was not found. Install it and make sure it is available on PATH.", exception);
        }

        try
        {
            _ipcStream = await ConnectIpcAsync(pipeName, cancellationToken);
            _readerCancellation = new CancellationTokenSource();
            _readerTask = ReadMessagesAsync(_ipcStream, _readerCancellation.Token);
        }
        catch
        {
            await TerminateProcessAsync();
            throw;
        }
    }

    private async Task<Stream> ConnectIpcAsync(string pipeName, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            while (!timeout.IsCancellationRequested)
            {
                if (_process is null || _process.HasExited)
                {
                    throw new InvalidOperationException("mpv exited before opening its control channel.");
                }

                if (OperatingSystem.IsWindows())
                {
                    var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                    try
                    {
                        await pipe.ConnectAsync(200, timeout.Token);
                        return pipe;
                    }
                    catch (TimeoutException)
                    {
                        pipe.Dispose();
                    }
                    catch (IOException)
                    {
                        pipe.Dispose();
                    }
                    catch (OperationCanceledException)
                    {
                        pipe.Dispose();
                        throw;
                    }
                }
                else
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(_ipcAddress!), timeout.Token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (SocketException)
                    {
                        socket.Dispose();
                    }
                    catch (OperationCanceledException)
                    {
                        socket.Dispose();
                        throw;
                    }
                }

                await Task.Delay(100, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("mpv did not open its IPC channel within five seconds.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new TimeoutException("mpv did not open its IPC channel within five seconds.");
    }

    private Task<JsonElement> SendCommandAsync(
        object?[] arguments,
        CancellationToken cancellationToken,
        Action<JsonElement>? onSuccess = null)
    {
        return SendAsync(
            writer =>
            {
                writer.WriteStartArray();
                foreach (object? argument in arguments)
                {
                    switch (argument)
                    {
                        case string text:
                            writer.WriteStringValue(text);
                            break;
                        case bool boolean:
                            writer.WriteBooleanValue(boolean);
                            break;
                        case double number:
                            writer.WriteNumberValue(number);
                            break;
                        default:
                            throw new ArgumentException("Unsupported IPC argument type.", nameof(arguments));
                    }
                }

                writer.WriteEndArray();
            },
            cancellationToken,
            onSuccess);
    }

    // Named arguments keep per-file options working across mpv versions, whose positional "loadfile" arguments changed.
    private Task<JsonElement> SendLoadFileAsync(
        Uri streamUri,
        string flags,
        string? options,
        Action<JsonElement> onSuccess,
        CancellationToken cancellationToken)
    {
        return SendAsync(
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("name", "loadfile");
                writer.WriteString("url", streamUri.AbsoluteUri);
                writer.WriteString("flags", flags);
                if (options is not null)
                {
                    writer.WriteString("options", options);
                }

                writer.WriteEndObject();
            },
            cancellationToken,
            onSuccess);
    }

    private async Task<JsonElement> SendAsync(
        Action<Utf8JsonWriter> writeCommand,
        CancellationToken cancellationToken,
        Action<JsonElement>? onSuccess)
    {
        Stream stream = _ipcStream ?? throw new InvalidOperationException("mpv is not connected.");
        int id = Interlocked.Increment(ref _requestId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCommands[id] = new PendingCommand(completion, onSuccess);

        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("command");
                writeCommand(writer);
                writer.WriteNumber("request_id", id);
                writer.WriteEndObject();
            }

            await _writeGate.WaitAsync(cancellationToken);
            try
            {
                await stream.WriteAsync(buffer.WrittenMemory, cancellationToken);
                await stream.WriteAsync("\n"u8.ToArray(), cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            finally
            {
                _writeGate.Release();
            }

            JsonElement response = await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            if (!IsSuccess(response))
            {
                throw new InvalidOperationException($"mpv rejected the command: {response.GetProperty("error").GetString()}");
            }

            return response;
        }
        finally
        {
            _pendingCommands.TryRemove(id, out _);
        }
    }

    private async Task ReadMessagesAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    break;
                }

                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement root = document.RootElement;
                if (root.TryGetProperty("request_id", out JsonElement requestId) &&
                    requestId.TryGetInt32(out int id) &&
                    _pendingCommands.TryGetValue(id, out PendingCommand? command))
                {
                    JsonElement response = root.Clone();
                    // Applied before reading the next line, so later events see the state this reply created.
                    if (IsSuccess(response))
                    {
                        command.OnSuccess?.Invoke(response);
                    }

                    command.Completion.TrySetResult(response);
                }
                else if (root.TryGetProperty("event", out JsonElement eventName))
                {
                    HandleEvent(eventName.GetString(), root);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void HandleEvent(string? eventName, JsonElement root)
    {
        long? entryId = root.TryGetProperty("playlist_entry_id", out JsonElement entry) && entry.TryGetInt64(out long value)
            ? value
            : null;
        switch (eventName)
        {
            case "start-file" when _preloaded is { } preloaded && entryId == preloaded.Id:
                _currentEntryId = entryId;
                _currentStreamUri = preloaded.StreamUri;
                _preloaded = null;
                PreloadedTrackStarted?.Invoke(this, preloaded.StreamUri);
                break;
            // With a preloaded entry, mpv starts it right after this event instead of going idle.
            case "end-file" when _preloaded is null
                                 && (entryId is null || _currentEntryId is null || entryId == _currentEntryId):
                string? reason = root.TryGetProperty("reason", out JsonElement reasonElement)
                    ? reasonElement.GetString()
                    : null;
                if (reason is "eof" or "error")
                {
                    Uri? streamUri = _currentStreamUri;
                    IsPlaying = false;
                    IsPaused = false;
                    if (reason == "eof")
                    {
                        TrackEnded?.Invoke(this, EventArgs.Empty);
                    }
                    else if (streamUri is not null)
                    {
                        TrackFailed?.Invoke(this, streamUri);
                    }
                }

                break;
        }
    }

    private static long? GetEntryId(JsonElement response)
    {
        return response.TryGetProperty("data", out JsonElement data)
               && data.ValueKind == JsonValueKind.Object
               && data.TryGetProperty("playlist_entry_id", out JsonElement entry)
               && entry.TryGetInt64(out long entryId)
            ? entryId
            : null;
    }

    private static bool IsSuccess(JsonElement response)
    {
        return !response.TryGetProperty("error", out JsonElement error) || error.GetString() == "success";
    }

    private static TimeSpan? ToTimeSpan(JsonElement response)
    {
        if (!response.TryGetProperty("data", out JsonElement data) || !data.TryGetDouble(out double seconds) || seconds < 0)
        {
            return null;
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_process is { HasExited: false })
        {
            try
            {
                await SendCommandAsync(["quit"], CancellationToken.None);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
            {
            }

            try
            {
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException)
            {
                _process.Kill(entireProcessTree: true);
            }
        }

        _readerCancellation?.Cancel();
        _ipcStream?.Dispose();
        if (_readerTask is not null)
        {
            try
            {
                await _readerTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        await TerminateProcessAsync();
        _readerCancellation?.Dispose();
        _lifecycleGate.Dispose();
        _writeGate.Dispose();
    }

    private async Task TerminateProcessAsync()
    {
        _readerCancellation?.Cancel();
        _ipcStream?.Dispose();
        _ipcStream = null;

        if (_process is { HasExited: false })
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }

        _process?.Dispose();
        _process = null;

        if (!OperatingSystem.IsWindows() && _ipcAddress is not null)
        {
            try
            {
                File.Delete(_ipcAddress);
            }
            catch (IOException)
            {
            }
        }

        IsPlaying = false;
        IsPaused = false;
        _currentEntryId = null;
        _currentStreamUri = null;
        _preloaded = null;
    }

    private sealed record PendingCommand(TaskCompletionSource<JsonElement> Completion, Action<JsonElement>? OnSuccess);

    private sealed record PreloadedEntry(long Id, Uri StreamUri);
}