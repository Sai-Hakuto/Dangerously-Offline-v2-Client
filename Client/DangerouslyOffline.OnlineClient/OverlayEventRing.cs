using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;

namespace DangerouslyOffline.OnlineClient;

/// <summary>
/// Launcher end of <c>overlay-events.bridge</c>: a file-backed ring of 256 slots that carries the server's events, the launcher
/// heartbeat and the link state to the terminal overlay in the game process. The launcher is the only writer of the ring; the
/// overlay only advances the read sequence and writes its own two time stamps.
/// </summary>
/// <remarks>
/// The other process reads the shared fields without any lock. Every field that tells it "this is ready" (slot sequence, write
/// sequence, epoch, link state, magic) is therefore stored with <see cref="PublishInt64"/> / <see cref="PublishInt32"/>, which put
/// a full memory barrier behind the store, and the overlay's fields are read with <see cref="ObserveInt64"/>, which puts one in
/// front of the load.
/// </remarks>
public sealed class OverlayEventRing : IDisposable
{
    public const int Magic = 0x31454F45, Version = 1, Header = 128, Slots = 256, SlotSize = 4096, SlotHeader = 16;

    /// <summary>State of the launcher's connection to the server, as the overlay shows it.</summary>
    public enum Link : int { Starting = 0, Online = 1, ServerUnreachable = 2, Unauthorized = 3, Stopping = 4 }

    // Header fields (byte offsets, little-endian).
    private const long MagicAt = 0;
    private const long VersionAt = 4;
    private const long SlotCountAt = 8;
    private const long SlotSizeAt = 12;
    private const long EpochAt = 16;
    private const long WriteSequenceAt = 24;
    private const long ReadSequenceAt = 32;
    private const long LauncherBeatAt = 40;
    private const long LinkStateAt = 48;
    private const long ServerFrameAt = 56;
    private const long ReconnectAt = 64;
    private const long OverlayBeatAt = 72;
    private const long OverlayInputAt = 80;

    // Slot fields (byte offsets inside one slot).
    private const long SlotSequenceAt = 0;
    private const long SlotLengthAt = 8;
    private const long SlotReservedAt = 12;

    private const long FileLength = Header + (long)Slots * SlotSize;
    private const int MaximumPayload = SlotSize - SlotHeader;

    /// <summary>Sent in place of an event that does not fit one slot.</summary>
    private static readonly byte[] OversizeMarker = """{"type":"resync","data":{"reason":"oversize","tabs":["all"]}}"""u8.ToArray();

    /// <summary>Sent once there is room again after events were dropped because the overlay fell a whole ring behind.</summary>
    private static readonly byte[] OverflowMarker = """{"type":"resync","data":{"reason":"overflow","tabs":["all"]}}"""u8.ToArray();

    private static readonly byte[] Blank = new byte[SlotSize];

    private readonly Lock turn = new();
    private readonly MemoryMappedFile sharedFile;
    private readonly MemoryMappedViewAccessor window;
    private long written;
    private bool overflowPending;
    private bool released;

    /// <summary>Creates the event file (it must not exist yet), maps it whole and publishes an empty ring with a fresh epoch.</summary>
    /// <exception cref="IOException">The file already exists.</exception>
    public OverlayEventRing(string path)
    {
        // The stream is only needed to create and size the file; the mapping keeps the file alive without it.
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            file.SetLength(FileLength);
            sharedFile = MemoryMappedFile.CreateFromFile(file, null, FileLength, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        }
        try
        {
            window = sharedFile.CreateViewAccessor(0, FileLength, MemoryMappedFileAccess.ReadWrite);
        }
        catch
        {
            sharedFile.Dispose();
            throw;
        }

        window.WriteArray(0, Blank, 0, Header);
        window.Write(VersionAt, Version);
        window.Write(SlotCountAt, Slots);
        window.Write(SlotSizeAt, SlotSize);
        PublishInt64(EpochAt, DrawEpoch());
        PublishInt32(MagicAt, Magic);   // last: a reader that sees the magic sees a complete header
    }

    /// <summary>The link state last written with <see cref="SetLink"/>; <see cref="Link.Stopping"/> after <see cref="Dispose"/>.</summary>
    public Link LinkState
    {
        get
        {
            lock (turn)
            {
                return released ? Link.Stopping : (Link)ObserveInt32(LinkStateAt);
            }
        }
    }

    /// <summary>The overlay's heartbeat in Unix ms (0 while no overlay has attached, and after <see cref="Dispose"/>).</summary>
    public long OverlayBeatMs => HeaderValue(OverlayBeatAt);

    /// <summary>Unix ms of the overlay's last input stamp (0 when none, and after <see cref="Dispose"/>).</summary>
    public long OverlayInputMs => HeaderValue(OverlayInputAt);

    /// <summary>The ring's identity; a new value tells the overlay that the ring was re-created. 0 after <see cref="Dispose"/>.</summary>
    public long Epoch => HeaderValue(EpochAt);

    /// <summary>
    /// Appends one event. Returns false when the event was dropped because the overlay is a whole ring behind; the overlay then
    /// gets one overflow marker as soon as there is room. A text that does not fit a slot is replaced by the oversize marker.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The ring was released.</exception>
    public bool Publish(string json)
    {
        lock (turn)
        {
            ObjectDisposedException.ThrowIf(released, this);
            FlushOverflowMarker();
            if (overflowPending)
            {
                return false;   // the marker must reach the overlay before any later event
            }

            var payload = Encoding.UTF8.GetBytes(json);
            if (payload.Length > MaximumPayload)
            {
                payload = OversizeMarker;
            }
            if (!HasRoom())
            {
                overflowPending = true;
                return false;
            }
            Append(payload);
            return true;
        }
    }

    /// <summary>Writes the overflow marker when one is owed and the overlay has made room. Does nothing after <see cref="Dispose"/>.</summary>
    public void FlushPending()
    {
        lock (turn)
        {
            if (!released)
            {
                FlushOverflowMarker();
            }
        }
    }

    /// <summary>Writes the launcher heartbeat (now).</summary>
    public void Beat()
    {
        lock (turn)
        {
            if (!released)
            {
                PublishInt64(LauncherBeatAt, UnixNowMs());
            }
        }
    }

    /// <summary>Writes the two time stamps and then, last, the link state.</summary>
    public void SetLink(Link state, long lastServerFrameMs, long reconnectAtMs)
    {
        lock (turn)
        {
            if (released)
            {
                return;
            }
            window.Write(ServerFrameAt, lastServerFrameMs);
            window.Write(ReconnectAt, reconnectAtMs);
            PublishInt32(LinkStateAt, (int)state);
        }
    }

    /// <summary>Empties the ring the way a restarted launcher would and gives it a new epoch, so the overlay starts over.</summary>
    public void NewEpoch()
    {
        lock (turn)
        {
            ObjectDisposedException.ThrowIf(released, this);
            written = 0;
            overflowPending = false;
            for (var slot = 0; slot < Slots; slot++)
            {
                window.WriteArray(Header + (long)slot * SlotSize, Blank, 0, SlotSize);
            }
            PublishInt64(WriteSequenceAt, 0);
            PublishInt64(ReadSequenceAt, 0);
            PublishInt64(EpochAt, DrawEpoch());
        }
    }

    /// <summary>Records that a frame just arrived from the server (now).</summary>
    public void MarkServerFrame()
    {
        lock (turn)
        {
            if (!released)
            {
                PublishInt64(ServerFrameAt, UnixNowMs());
            }
        }
    }

    /// <summary>Releases the view and the mapping; afterwards the file can be deleted. Later calls do nothing.</summary>
    public void Dispose()
    {
        lock (turn)
        {
            if (released)
            {
                return;
            }
            released = true;
            window.Dispose();
            sharedFile.Dispose();
        }
    }

    // ------------------------------------------------------------------ ring

    /// <summary>True while the writer would not overwrite an event the overlay has not consumed yet.</summary>
    private bool HasRoom()
    {
        var consumed = ObserveInt64(ReadSequenceAt);
        if (consumed < 0 || consumed > written)
        {
            consumed = written;   // a value that cannot be right counts as "caught up"
        }
        return written - consumed < Slots;
    }

    private void FlushOverflowMarker()
    {
        if (overflowPending && HasRoom())
        {
            Append(OverflowMarker);
            overflowPending = false;
        }
    }

    /// <summary>Writes event number <see cref="written"/>: payload, length, then the slot sequence, then the header write sequence.</summary>
    private void Append(byte[] payload)
    {
        var slot = Header + written % Slots * SlotSize;
        var sequence = written + 1;
        window.WriteArray(slot + SlotHeader, payload, 0, payload.Length);
        window.Write(slot + SlotLengthAt, payload.Length);
        window.Write(slot + SlotReservedAt, 0);
        PublishInt64(slot + SlotSequenceAt, sequence);
        PublishInt64(WriteSequenceAt, sequence);
        written = sequence;
    }

    // ------------------------------------------------------------------ shared memory access

    private long HeaderValue(long offset)
    {
        lock (turn)
        {
            return released ? 0 : ObserveInt64(offset);
        }
    }

    /// <summary>Store that the other process may act on: everything written before it is visible once this value is.</summary>
    private void PublishInt64(long offset, long value)
    {
        window.Write(offset, value);
        Thread.MemoryBarrier();
    }

    /// <inheritdoc cref="PublishInt64"/>
    private void PublishInt32(long offset, int value)
    {
        window.Write(offset, value);
        Thread.MemoryBarrier();
    }

    /// <summary>Load of a field the other process may change at any moment: never an older value than the one already in memory.</summary>
    private long ObserveInt64(long offset)
    {
        Thread.MemoryBarrier();
        return window.ReadInt64(offset);
    }

    /// <inheritdoc cref="ObserveInt64"/>
    private int ObserveInt32(long offset)
    {
        Thread.MemoryBarrier();
        return window.ReadInt32(offset);
    }

    // ------------------------------------------------------------------ helpers

    private static long UnixNowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>A positive, non-zero 63-bit number from the cryptographic random generator.</summary>
    private static long DrawEpoch()
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        long epoch;
        do
        {
            RandomNumberGenerator.Fill(bytes);
            epoch = BinaryPrimitives.ReadInt64LittleEndian(bytes) & long.MaxValue;
        }
        while (epoch == 0);
        return epoch;
    }
}
