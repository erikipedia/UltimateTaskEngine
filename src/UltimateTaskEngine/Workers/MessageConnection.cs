using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UltimateTaskEngine;

/// <summary>
/// Sends and receives messages over any two-way stream. Each is JSON, preceded by its length in bytes as a
/// 32-bit little-endian number.
/// </summary>
internal sealed class MessageConnection(Stream stream) : IAsyncDisposable
{
    public const int MaxMessageBytes = 256 * 1024 * 1024;

    private const int ChunkBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter() },

        // Task inputs and outputs are nested inside. Their own depth is limited where they're converted.
        MaxDepth = 1024,
    };

    private readonly SemaphoreSlim _sending = new(1, 1);
    private int _maxReadBytes = MaxMessageBytes;
    private long _activity;

    /// <summary>
    /// Grows whenever the other side shows life: something arrives from it, or it takes in another part of a
    /// large message.
    /// </summary>
    public long Activity => Interlocked.Read(ref _activity);

    /// <summary>
    /// The largest message that's read. Lower it while the other side isn't trusted yet, so it can't make this
    /// side set aside a lot of memory.
    /// </summary>
    public int MaxReadBytes
    {
        get => _maxReadBytes;
        set => _maxReadBytes = value is > 0 and <= MaxMessageBytes ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    /// <summary>Sends a message. Safe to call from several threads at once.</summary>
    /// <param name="message">The message.</param>
    /// <param name="cancellationToken">
    /// Stops waiting for other messages to be sent first. Once this one is on its way it's sent completely, because the
    /// other side couldn't make sense of a part.
    /// </param>
    /// <exception cref="InvalidDataException">The message is too large. Nothing was sent.</exception>
    /// <exception cref="OperationCanceledException">Cancelled in time. Nothing was sent.</exception>
    public async Task SendAsync(WorkerMessage message, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (body.Length > MaxMessageBytes)
        {
            throw new InvalidDataException(
                $"The data is too large to pass between processes: {body.Length:N0} bytes, and the limit is {MaxMessageBytes:N0}.");
        }

        var length = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, body.Length);
        await _sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(length, CancellationToken.None).ConfigureAwait(false);
            for (var start = 0; start < body.Length; start += ChunkBytes)
            {
                var chunk = body.AsMemory(start, Math.Min(ChunkBytes, body.Length - start));
                await stream.WriteAsync(chunk, CancellationToken.None).ConfigureAwait(false);
                if (start > 0)
                {
                    // Not for the first part, because a small message can be sent even if nobody reads it.
                    Interlocked.Increment(ref _activity);
                }
            }

            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>Waits for the next message. Only one caller at a time.</summary>
    /// <returns>The message, or null if the other side closed the connection.</returns>
    /// <exception cref="InvalidDataException">What arrived isn't a message.</exception>
    public async Task<WorkerMessage?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var header = new byte[sizeof(int)];
        if (!await FillAsync(header, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > _maxReadBytes)
        {
            throw new InvalidDataException($"A message can't be {length} bytes long.");
        }

        var body = new byte[length];
        if (!await FillAsync(body, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<WorkerMessage>(body, Json) ?? throw new InvalidDataException("A message is null.");
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new InvalidDataException($"A message can't be read. {exception.Message}", exception);
        }
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();

    private async Task<bool> FillAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        while (!buffer.IsEmpty)
        {
            var count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return false;
            }

            Interlocked.Increment(ref _activity);
            buffer = buffer[count..];
        }

        return true;
    }
}
