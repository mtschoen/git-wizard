using System.Buffers;

namespace GitWizard;

public partial class GitWizardRepository
{
    struct IndexBufferReader(Stream stream, long length)
    {
        readonly Stream _stream = stream;
        readonly long _length = length;
        byte[]? _buffer = ArrayPool<byte>.Shared.Rent(IndexReadBufferSize);
        int _offset;
        int _available;

        public long Position { get; private set; }
        public readonly ReadOnlySpan<byte> PeekSpan(int count) => _buffer.AsSpan(_offset, count);

        public bool Ensure(int count)
        {
            if (_available >= count)
            {
                return true;
            }

            if (_buffer == null)
            {
                return false;
            }

            if (count > _buffer.Length)
            {
                var grown = ArrayPool<byte>.Shared.Rent(count);
                if (_available > 0)
                {
                    Buffer.BlockCopy(_buffer, _offset, grown, 0, _available);
                }

                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = grown;
                _offset = 0;
            }
            else if (_offset > 0)
            {
                if (_available > 0)
                {
                    Buffer.BlockCopy(_buffer, _offset, _buffer, 0, _available);
                }

                _offset = 0;
            }

            while (_available < count)
            {
                var read = _stream.Read(_buffer, _available, _buffer.Length - _available);
                if (read == 0)
                {
                    return false;
                }

                _available += read;
            }

            return true;
        }

        public void Consume(int count)
        {
            _offset += count;
            _available -= count;
            Position += count;
        }

        public bool TryReadByte(out byte value)
        {
            if (!Ensure(1))
            {
                value = 0;
                return false;
            }

            value = _buffer![_offset++];
            _available--;
            Position++;
            return true;
        }

        public bool TrySkip(long count)
        {
            if (count < 0 || Position + count > _length)
            {
                return false;
            }

            if (count <= _available)
            {
                _offset += (int)count;
                _available -= (int)count;
                Position += count;
                return true;
            }

            var remaining = count - _available;
            _offset = 0;
            _available = 0;
            _stream.Seek(remaining, SeekOrigin.Current);
            Position += count;
            return true;
        }

        public void Dispose()
        {
            if (_buffer != null)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = null;
            }
        }
    }
}
