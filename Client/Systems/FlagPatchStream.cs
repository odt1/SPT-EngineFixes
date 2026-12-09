using System;
using System.IO;

namespace EngineFixes.Systems;

/// <summary>
/// Read-only, seekable view of a bundle file that returns 1 at the given offsets. Only a byte that holds 0 is
/// changed, so a stale offset can never write anything but the streamable flag; nothing is written to disk or buffered.
/// </summary>
/// <remarks>
/// Each member is individually atomic (one lock guards the logical position and the inner file), and every
/// <see cref="Read(byte[], int, int)"/> re-seeks the inner file to the logical position, so it never depends on inner state.
/// A <see cref="Stream"/> has no positional read, though, so a <c>Seek</c> followed by a <c>Read</c> is only correct when no
/// other thread interleaves its own pair on the same stream. This class assumes Unity serializes access per stream (one
/// archive reader per <c>LoadFromStreamAsync</c> stream); no Unity documentation or knowledge-base entry guarantees it, and
/// the assumption rests only on FTLS 1.3.0 loading bundles through this same stream design without corruption.
/// </remarks>
internal sealed class FlagPatchStream : Stream
{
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
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.RandomAccess);
        return new FlagPatchStream(file, flags);
    }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => _inner.Length;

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
        lock (_gate)
        {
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
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                _ => _inner.Length + offset,
            };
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
