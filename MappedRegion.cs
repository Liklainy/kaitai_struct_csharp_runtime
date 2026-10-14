using System;
using System.Buffers;
using System.IO;
using System.IO.MemoryMappedFiles;

namespace Kaitai
{
    /// <summary>
    /// A read-only memory-mapped view of a whole file, addressed with 64-bit offsets.
    /// </summary>
    /// <remarks>
    /// The mapping lives until <see cref="Dispose"/> is called or, failing that, until the region
    /// is garbage collected. Every <see cref="GetSpan"/> after disposal throws
    /// <see cref="ObjectDisposedException"/>, so code holding only <see cref="KaitaiStream"/>s or
    /// <see cref="ReadOnlyMemory{T}"/> cannot touch unmapped memory.
    /// </remarks>
    internal sealed unsafe class MappedRegion : IDisposable
    {
        private MemoryMappedFile _file;
        private MemoryMappedViewAccessor _view;
        private byte* _pointer;

        public long Length { get; }

        private MappedRegion(MemoryMappedFile file, long length)
        {
            _file = file;
            try
            {
                _view = file.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
                byte* pointer = null;
                _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
                _pointer = pointer + _view.PointerOffset;
            }
            catch
            {
                _view?.Dispose();
                file.Dispose();
                throw;
            }
            Length = length;
        }

        /// <summary>
        /// Maps <paramref name="fs"/>, which must not be empty.
        /// </summary>
        /// <param name="fs">File to map</param>
        /// <param name="leaveOpen">Whether <paramref name="fs"/> stays open when the region is disposed</param>
        public static MappedRegion Map(FileStream fs, bool leaveOpen)
        {
            long length = fs.Length;
            MemoryMappedFile file = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen);
            return new MappedRegion(file, length);
        }

        public ReadOnlySpan<byte> GetSpan(long offset, int length)
        {
            return new ReadOnlySpan<byte>(PointerAt(offset), length);
        }

        public byte* PointerAt(long offset)
        {
            byte* pointer = _pointer;
            if (pointer == null)
                throw new ObjectDisposedException(nameof(KaitaiStream), "The memory-mapped file has been closed.");
            return pointer + offset;
        }

        public void Dispose()
        {
            ReleasePointer();
            _view?.Dispose();
            _view = null;
            _file?.Dispose();
            _file = null;
            GC.SuppressFinalize(this);
        }

        ~MappedRegion()
        {
            // The view handle's own (critical) finalizer unmaps the view once the pointer is released.
            ReleasePointer();
        }

        private void ReleasePointer()
        {
            if (_pointer != null)
            {
                _pointer = null;
                _view.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
    }

    /// <summary>
    /// Exposes up to <see cref="int.MaxValue"/> bytes of a <see cref="MappedRegion"/> as
    /// <see cref="Memory{T}"/>. Holding the memory keeps the region from being collected.
    /// </summary>
    internal sealed unsafe class MappedMemory : MemoryManager<byte>
    {
        private readonly MappedRegion _region;
        private readonly long _offset;
        private readonly int _length;

        public MappedMemory(MappedRegion region, long offset, int length)
        {
            _region = region;
            _offset = offset;
            _length = length;
        }

        public override Span<byte> GetSpan()
        {
            return new Span<byte>(_region.PointerAt(_offset), _length);
        }

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(elementIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(elementIndex, _length);
            // Mapped memory never moves; there is nothing to pin.
            return new MemoryHandle(_region.PointerAt(_offset + elementIndex));
        }

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}
