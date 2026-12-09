using System;
using System.IO;

namespace EngineFixes.Systems;

/// <summary>
/// Read-only, seekable view of a bundle file that returns 1 at the given offsets. Only a byte that holds 0 is
/// changed, so a stale offset can never write anything but the streamable flag; nothing is written to disk.
/// </summary>
/// <remarks>
/// Each member is individually atomic (one lock guards the logical position and the inner file). A
/// <see cref="Read(byte[], int, int)"/> moves the inner file only when it is not already at the logical position, so
/// the sequential reads Unity issues keep the inner stream's own read buffer (seeking a <see cref="FileStream"/> discards it).
/// A <see cref="Stream"/> has no positional read, though, so a <c>Seek</c> followed by a <c>Read</c> is only correct when no
/// other thread interleaves its own pair on the same stream. This class relies on Unity serializing access per archive:
/// the PR #2 zero-trust review verified natively (UnityPlayer.dll, Binary Ninja HLIL) that
/// <c>ArchiveStorageReader::ReadFromStorage</c> wraps every <c>ManagedStreamFile::Read</c> (its managed seek + read pair)
/// in the archive's critical section, so the pair is never interleaved on one <c>LoadFromStreamAsync</c> stream. That
/// proof is the reviewer's; it was not re-derived here.
/// </remarks>
internal sealed class FlagPatchStream : Stream
{
    /// <summary>
    /// Buffer of the inner file stream. Unity reads through its own 32 KB buffer (<c>managedReadBufferSize</c> defaults to 0,
    /// i.e. the engine default), so a larger inner buffer only reads ahead twice per request; reads of this size or more
    /// bypass the buffer.
    /// </summary>
    internal const int InnerBufferBytes = 4096;

    private readonly Stream _inner;
    private readonly long[] _flags;
    private readonly object _gate = new();
    private long _position;

    /// <summary>Wraps <paramref name="inner"/> (owned and disposed with this stream); <paramref name="flags"/> must be ascending.</summary>
    internal FlagPatchStream(Stream inner, long[] flags)
    {
        _inner = inner;
        _flags = flags;
    }

    /// <summary>Opens <paramref name="path"/> for shared reading and wraps it.</summary>
    internal static FlagPatchStream Open(string path, long[] flags)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, InnerBufferBytes, FileOptions.RandomAccess);
        return new FlagPatchStream(file, flags);
    }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            lock (_gate)
                return _inner.Length;
        }
    }

    public override long Position
    {
        get
        {
            lock (_gate)
                return _position;
        }
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (buffer == null)
            throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || count > buffer.Length - offset)
            throw new ArgumentOutOfRangeException(count < 0 ? nameof(count) : nameof(offset));

        lock (_gate)
        {
            if (_inner.Position != _position)
                _inner.Position = _position;
            int read = _inner.Read(buffer, offset, count);
            if (read <= 0)
                return read;

            long end = _position + read;
            int first = Array.BinarySearch(_flags, _position);
            if (first < 0)
                first = ~first;
            for (int i = first; i < _flags.Length && _flags[i] < end; i++)
            {
                int at = offset + (int)(_flags[i] - _position);
                if (buffer[at] == 0)
                    buffer[at] = 1;
            }

            _position = end;
            return read;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        lock (_gate)
        {
            long basis = origin switch
            {
                SeekOrigin.Begin => 0,
                SeekOrigin.Current => _position,
                SeekOrigin.End => _inner.Length,
                _ => throw new ArgumentException("Invalid seek origin.", nameof(origin)),
            };

            // basis is never negative, so only a positive offset can overflow.
            if (offset > long.MaxValue - basis)
                throw new IOException("Seek beyond the supported range.");
            long target = basis + offset;
            if (target < 0)
                throw new IOException("Seek before the start of the bundle.");
            return _position = target;
        }
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
                _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
