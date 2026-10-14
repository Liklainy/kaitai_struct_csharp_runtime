using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Kaitai
{
    /// <summary>
    /// The base Kaitai stream which exposes an API for the Kaitai Struct framework.
    /// </summary>
    /// <remarks>
    /// The stream is a read-only view over a contiguous block of memory: a managed buffer, or a
    /// memory-mapped file. Primitive reads decode straight from that memory without allocating,
    /// and <see cref="Substream"/> / <see cref="ReadBytesAsMemory"/> hand out slices of it without
    /// copying.
    /// </remarks>
    public partial class KaitaiStream : IDisposable
    {
        #region Constructors

        /// <summary>
        /// Creates a KaitaiStream over the contents of <paramref name="stream"/>.
        /// </summary>
        /// <remarks>
        /// A <see cref="MemoryStream"/> whose buffer is publicly visible (see
        /// <see cref="MemoryStream.TryGetBuffer"/>) is wrapped without copying; its buffer must not
        /// be modified while this stream is in use. A <see cref="FileStream"/> too large for a byte
        /// array is memory-mapped. Any other stream is read into memory once: a seekable stream
        /// entirely (positions stay absolute, starting at its current position), a non-seekable one
        /// from its current position to the end. Disposing this KaitaiStream disposes
        /// <paramref name="stream"/>.
        /// </remarks>
        public KaitaiStream(Stream stream) : this(FromStream(stream))
        {
        }

        ///<summary>
        /// Creates a KaitaiStream backed by a file (RO). Files that fit in a byte array are read
        /// into memory and closed right away; larger files are memory-mapped (see <see cref="MapFile"/>).
        ///</summary>
        public KaitaiStream(string file) : this(FromFile(file))
        {
        }

        ///<summary>
        ///Creates a KaitaiStream backed by a byte buffer. The buffer is not copied.
        ///</summary>
        public KaitaiStream(byte[] bytes) : this(new ReadOnlyMemory<byte>(bytes ?? throw new ArgumentNullException(nameof(bytes))))
        {
        }

        ///<summary>
        ///Creates a KaitaiStream backed by a memory region. The memory is not copied.
        ///</summary>
        public KaitaiStream(ReadOnlyMemory<byte> data)
        {
            _data = data;
        }

        /// <summary>
        /// Creates a KaitaiStream over a memory-mapped, read-only view of a file, of any size.
        /// </summary>
        /// <remarks>
        /// Pages are loaded by the OS on first access, so parsing only part of a large file only
        /// reads that part. The file stays open and mapped until this stream is disposed (or, if it
        /// never is, garbage collected). After disposal, reading from this stream, its substreams or
        /// memory obtained from them throws <see cref="ObjectDisposedException"/>; spans obtained
        /// earlier must not be used any more.
        /// </remarks>
        /// <param name="path">Path of the file to map</param>
        public static KaitaiStream MapFile(string path)
        {
            FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (fs.Length == 0)
                {
                    fs.Dispose();
                    return new KaitaiStream(ReadOnlyMemory<byte>.Empty);
                }
                return new KaitaiStream(FromRegion(MappedRegion.Map(fs, leaveOpen: false), null, 0));
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }

        private KaitaiStream(Init init)
        {
            _data = init.Data;
            _ext = init.Ext;
            _pos = init.Pos;
        }

        /// <summary>Constructor arguments computed by the static factory helpers below.</summary>
        private readonly struct Init
        {
            public readonly ReadOnlyMemory<byte> Data;
            public readonly Extension Ext;
            public readonly long Pos;

            public Init(ReadOnlyMemory<byte> data, Extension ext, long pos)
            {
                Data = data;
                Ext = ext;
                Pos = pos;
            }
        }

        private static Init FromStream(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            Extension owner = new Extension { OwnedStream = stream };

            if (stream is MemoryStream ms && ms.TryGetBuffer(out ArraySegment<byte> segment))
                return new Init(segment, owner, ms.Position);

            if (stream.CanSeek)
            {
                long start = stream.Position;
                long length = stream.Length;
                if (length > Array.MaxLength)
                {
                    if (stream is FileStream fs)
                        return FromRegion(MappedRegion.Map(fs, leaveOpen: true), stream, start);
                    throw new NotSupportedException("stream is " + length + " bytes long, but streams other than FileStream are limited to " + Array.MaxLength + " bytes");
                }
                byte[] buffer = GC.AllocateUninitializedArray<byte>((int) length);
                stream.Position = 0;
                stream.ReadExactly(buffer);
                stream.Position = start;
                return new Init(buffer, owner, start);
            }

            MemoryStream copy = new MemoryStream();
            stream.CopyTo(copy);
            return new Init(new ReadOnlyMemory<byte>(copy.GetBuffer(), 0, (int) copy.Length), owner, 0);
        }

        private static Init FromFile(string file)
        {
            if (new FileInfo(file).Length <= Array.MaxLength)
                return new Init(File.ReadAllBytes(file), null, 0);
            KaitaiStream mapped = MapFile(file);
            return new Init(mapped._data, mapped._ext, 0);
        }

        /// <summary>
        /// A root stream over a whole mapped region. Regions up to <see cref="MaxMemoryLength"/>
        /// bytes are exposed as <see cref="ReadOnlyMemory{T}"/>; larger ones are read through
        /// <see cref="Extension.Large"/>.
        /// </summary>
        private static Init FromRegion(MappedRegion region, Stream ownedStream, long pos)
        {
            Extension ext = new Extension { OwnedStream = ownedStream, OwnedRegion = region };
            if (region.Length <= MaxMemoryLength)
                return new Init(new MappedMemory(region, 0, (int) region.Length).Memory, ext, pos);

            ext.Large = region;
            ext.LargeLength = region.Length;
            return new Init(ReadOnlyMemory<byte>.Empty, ext, pos);
        }

        /// <summary>
        /// Largest stream exposed as <see cref="ReadOnlyMemory{T}"/>. Only lowered by tests, to
        /// exercise the code path for mapped files beyond that size.
        /// </summary>
        internal static long MaxMemoryLength = int.MaxValue;

        /// <summary>
        /// State that only some streams have, kept out of line so that substreams stay small.
        /// </summary>
        private sealed class Extension
        {
            /// <summary>Stream disposed together with this KaitaiStream.</summary>
            public Stream OwnedStream;
            /// <summary>Mapping released together with this KaitaiStream.</summary>
            public MappedRegion OwnedRegion;
            /// <summary>If set, data is read from this region (a root stream over more than <see cref="MaxMemoryLength"/> bytes) instead of <see cref="_data"/>.</summary>
            public MappedRegion Large;
            public long LargeLength;
        }

        private readonly ReadOnlyMemory<byte> _data;
        private readonly Extension _ext;
        private long _pos;
        private int BitsLeft = 0;
        private ulong Bits = 0;

        #endregion

        #region Stream positioning

        /// <summary>
        /// Check if the stream position is at the end of the stream
        /// </summary>
        public bool IsEof
        {
            get { return _pos >= Length && BitsLeft == 0; }
        }

        /// <summary>
        /// Seek to a specific position from the beginning of the stream
        /// </summary>
        /// <param name="position">The position to seek to</param>
        public void Seek(long position)
        {
            AlignToByte();
            if (position < 0)
                throw new IOException("An attempt was made to move the position before the beginning of the stream.");
            _pos = position;
        }

        /// <summary>
        /// Get the current position in the stream
        /// </summary>
        public long Pos
        {
            get { return _pos; }
        }

        /// <summary>
        /// Get the total length of the stream (ie. file size)
        /// </summary>
        public long Size
        {
            get { return Length; }
        }

        private long Length
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                Extension ext = _ext;
                return ext == null || ext.Large == null ? _data.Length : ext.LargeLength;
            }
        }

        /// <summary>
        /// A read-only, seekable <see cref="Stream"/> over this stream's data. It shares the
        /// position with this KaitaiStream: reading or seeking one moves the other.
        /// </summary>
        public Stream BaseStream
        {
            get { return new StreamView(this); }
        }

        #endregion

        #region Zero-copy access

        /// <summary>
        /// The whole memory region this stream reads from, independent of the current position.
        /// </summary>
        /// <exception cref="NotSupportedException">The stream is a memory-mapped file larger than <see cref="int.MaxValue"/> bytes.</exception>
        public ReadOnlyMemory<byte> AsMemory()
        {
            Extension ext = _ext;
            if (ext != null && ext.Large != null)
                throw new NotSupportedException("stream is " + ext.LargeLength + " bytes long, too large for ReadOnlyMemory<byte>");
            return _data;
        }

        /// <summary>
        /// Creates a stream over the next <paramref name="size"/> bytes and advances past them.
        /// The new stream shares this stream's memory; nothing is copied.
        /// </summary>
        /// <param name="size">Size of the substream in bytes</param>
        public KaitaiStream Substream(long size)
        {
            return new KaitaiStream(ReadBytesAsMemory(size));
        }

        /// <summary>
        /// Reads a fixed number of bytes as a slice of the underlying memory, without copying.
        /// </summary>
        /// <param name="count">The number of bytes to read</param>
        public ReadOnlyMemory<byte> ReadBytesAsMemory(long count)
        {
            AlignToByte();
            int n = CheckCount(count);
            long start = _pos;
            Take(n);
            Extension ext = _ext;
            if (ext == null || ext.Large == null)
                return _data.Slice((int) start, n);
            return new MappedMemory(ext.Large, start, n).Memory;
        }

        /// <summary>
        /// Reads a fixed number of bytes as a span over the underlying memory, without copying.
        /// </summary>
        /// <param name="count">The number of bytes to read</param>
        public ReadOnlySpan<byte> ReadBytesAsSpan(long count)
        {
            AlignToByte();
            return Take(CheckCount(count));
        }

        /// <summary>
        /// Reads all the remaining bytes as a slice of the underlying memory, without copying.
        /// </summary>
        public ReadOnlyMemory<byte> ReadBytesFullAsMemory()
        {
            return ReadBytesAsMemory(Length - _pos);
        }

        /// <summary>
        /// Advances the position by <paramref name="count"/> bytes and returns the bytes passed over.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ReadOnlySpan<byte> Take(int count)
        {
            Extension ext = _ext;
            if (ext != null && ext.Large != null)
                return TakeLarge(ext, count);

            long start = _pos;
            long end = start + count;
            if ((ulong) end > (ulong) _data.Length)
                ThrowEndOfStream(count);
            _pos = end;
            return _data.Span.Slice((int) start, count);
        }

        private ReadOnlySpan<byte> TakeLarge(Extension ext, int count)
        {
            long start = _pos;
            long end = start + count;
            if ((ulong) end > (ulong) ext.LargeLength)
                ThrowEndOfStream(count);
            ReadOnlySpan<byte> span = ext.Large.GetSpan(start, count);
            _pos = end;
            return span;
        }

        /// <summary>
        /// The bytes from the current position to the end of the stream (empty if past the end),
        /// but at most <see cref="int.MaxValue"/> of them.
        /// </summary>
        private ReadOnlySpan<byte> Remaining
        {
            get
            {
                Extension ext = _ext;
                if (ext == null || ext.Large == null)
                    return _pos >= _data.Length ? ReadOnlySpan<byte>.Empty : _data.Span.Slice((int) _pos);
                if (_pos >= ext.LargeLength)
                    return ReadOnlySpan<byte>.Empty;
                return ext.Large.GetSpan(_pos, (int) Math.Min(ext.LargeLength - _pos, int.MaxValue));
            }
        }

        private static int CheckCount(long count)
        {
            if (count < 0 || count > Int32.MaxValue)
                throw new ArgumentOutOfRangeException("requested " + count + " bytes, while only non-negative int32 amount of bytes possible");
            return (int) count;
        }

        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowEndOfStream(long count)
        {
            long available = Math.Max(0, Length - _pos);
            throw new EndOfStreamException("requested " + count + " bytes, but got only " + available + " bytes");
        }

        #endregion

        #region Integer types

        #region Signed

        /// <summary>
        /// Read a signed byte from the stream
        /// </summary>
        /// <returns></returns>
        public sbyte ReadS1()
        {
            AlignToByte();
            return (sbyte) Take(1)[0];
        }

        #region Big-endian

        /// <summary>
        /// Read a signed short from the stream (big endian)
        /// </summary>
        /// <returns></returns>
        public short ReadS2be()
        {
            AlignToByte();
            return BinaryPrimitives.ReadInt16BigEndian(Take(2));
        }

        /// <summary>
        /// Read a signed int from the stream (big endian)
        /// </summary>
        /// <returns></returns>
        public int ReadS4be()
        {
            AlignToByte();
            return BinaryPrimitives.ReadInt32BigEndian(Take(4));
        }

        /// <summary>
        /// Read a signed long from the stream (big endian)
        /// </summary>
        /// <returns></returns>
        public long ReadS8be()
        {
            AlignToByte();
            return BinaryPrimitives.ReadInt64BigEndian(Take(8));
        }

        #endregion

        #region Little-endian

        /// <summary>
        /// Read a signed short from the stream (little endian)
        /// </summary>
        /// <returns></returns>
        public short ReadS2le()
        {
            AlignToByte();
            return BinaryPrimitives.ReadInt16LittleEndian(Take(2));
        }

        /// <summary>
        /// Read a signed int from the stream (little endian)
        /// </summary>
        /// <returns></returns>
        public int ReadS4le()
        {
            AlignToByte();
            return BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        }

        /// <summary>
        /// Read a signed long from the stream (little endian)
        /// </summary>
        /// <returns></returns>
        public long ReadS8le()
        {
            AlignToByte();
            return BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        }

        #endregion

        #endregion

        #region Unsigned

        /// <summary>
        /// Read an unsigned byte from the stream
        /// </summary>
        /// <returns></returns>
        public byte ReadU1()
        {
            AlignToByte();
            return Take(1)[0];
        }

        #region Big-endian

        /// <summary>
        /// Read an unsigned short from the stream (big endian)
        /// </summary>
        /// <returns></returns>
        public ushort ReadU2be()
        {
            AlignToByte();
            return BinaryPrimitives.ReadUInt16BigEndian(Take(2));
        }

        /// <summary>
        /// Read an unsigned int from the stream (big endian)
        /// </summary>
        /// <returns></returns>
        public uint ReadU4be()
        {
            AlignToByte();
            return BinaryPrimitives.ReadUInt32BigEndian(Take(4));
        }

        /// <summary>
        /// Read an unsigned long from the stream (big endian)
        /// </summary>
        /// <returns></returns>
        public ulong ReadU8be()
        {
            AlignToByte();
            return BinaryPrimitives.ReadUInt64BigEndian(Take(8));
        }

        #endregion

        #region Little-endian

        /// <summary>
        /// Read an unsigned short from the stream (little endian)
        /// </summary>
        /// <returns></returns>
        public ushort ReadU2le()
        {
            AlignToByte();
            return BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        }

        /// <summary>
        /// Read an unsigned int from the stream (little endian)
        /// </summary>
        /// <returns></returns>
        public uint ReadU4le()
        {
            AlignToByte();
            return BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        }

        /// <summary>
        /// Read an unsigned long from the stream (little endian)
        /// </summary>
        /// <returns></returns>
        public ulong ReadU8le()
        {
            AlignToByte();
            return BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        }

        #endregion

        #endregion

        #endregion

        #region Floating point types

        #region Big-endian

        /// <summary>
        /// Read a single-precision floating point value from the stream (big endian)
        /// </summary>
        /// <returns></returns>
        public float ReadF4be()
        {
            AlignToByte();
            return BinaryPrimitives.ReadSingleBigEndian(Take(4));
        }

        /// <summary>
        /// Read a double-precision floating point value from the stream (big endian)
        /// </summary>
        /// <returns></returns>
        public double ReadF8be()
        {
            AlignToByte();
            return BinaryPrimitives.ReadDoubleBigEndian(Take(8));
        }

        #endregion

        #region Little-endian

        /// <summary>
        /// Read a single-precision floating point value from the stream (little endian)
        /// </summary>
        /// <returns></returns>
        public float ReadF4le()
        {
            AlignToByte();
            return BinaryPrimitives.ReadSingleLittleEndian(Take(4));
        }

        /// <summary>
        /// Read a double-precision floating point value from the stream (little endian)
        /// </summary>
        /// <returns></returns>
        public double ReadF8le()
        {
            AlignToByte();
            return BinaryPrimitives.ReadDoubleLittleEndian(Take(8));
        }

        #endregion

        #endregion

        #region Unaligned bit values

        public void AlignToByte()
        {
            BitsLeft = 0;
            Bits = 0;
        }

        /// <summary>
        /// Read a n-bit integer in a big-endian manner from the stream
        /// </summary>
        /// <returns></returns>
        public ulong ReadBitsIntBe(int n)
        {
            ulong res = 0;

            int bitsNeeded = n - BitsLeft;
            BitsLeft = -bitsNeeded & 7; // `-bitsNeeded mod 8`

            if (bitsNeeded > 0)
            {
                // 1 bit  => 1 byte
                // 8 bits => 1 byte
                // 9 bits => 2 bytes
                int bytesNeeded = ((bitsNeeded - 1) / 8) + 1; // `ceil(bitsNeeded / 8)`
                ReadOnlySpan<byte> buf = Take(bytesNeeded);
                for (int i = 0; i < bytesNeeded; i++)
                {
                    res = res << 8 | buf[i];
                }

                ulong newBits = res;
                res = res >> BitsLeft | Bits << bitsNeeded;
                Bits = newBits; // will be masked at the end of the function
            }
            else
            {
                res = Bits >> -bitsNeeded; // shift unneeded bits out
            }

            ulong mask = (1UL << BitsLeft) - 1; // `BitsLeft` is in range 0..7, so `(1UL << 64)` does not have to be considered
            Bits &= mask;

            return res;
        }

        [Obsolete("use ReadBitsIntBe instead")]
        public ulong ReadBitsInt(int n)
        {
            return ReadBitsIntBe(n);
        }

        /// <summary>
        /// Read a n-bit integer in a little-endian manner from the stream
        /// </summary>
        /// <returns></returns>
        public ulong ReadBitsIntLe(int n)
        {
            ulong res = 0;
            int bitsNeeded = n - BitsLeft;

            if (bitsNeeded > 0)
            {
                // 1 bit  => 1 byte
                // 8 bits => 1 byte
                // 9 bits => 2 bytes
                int bytesNeeded = ((bitsNeeded - 1) / 8) + 1; // `ceil(bitsNeeded / 8)`
                ReadOnlySpan<byte> buf = Take(bytesNeeded);
                for (int i = 0; i < bytesNeeded; i++)
                {
                    res |= ((ulong)buf[i]) << (i * 8);
                }

                // NB: in C#, bit shift operators on left-hand operand of type `ulong` work
                // as if the right-hand operand were subjected to `& 63` (`& 0b11_1111`) (see
                // https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/operators/bitwise-and-shift-operators#shift-count-of-the-shift-operators),
                // so `res >> 64` is equivalent to `res >> 0` (but we don't want that)
                ulong newBits = bitsNeeded < 64 ? res >> bitsNeeded : 0;
                res = res << BitsLeft | Bits;
                Bits = newBits;
            }
            else
            {
                res = Bits;
                Bits >>= n;
            }

            BitsLeft = -bitsNeeded & 7; // `-bitsNeeded mod 8`

            if (n < 64)
            {
                ulong mask = (1UL << n) - 1;
                res &= mask;
            }
            // if `n == 64`, do nothing
            return res;
        }

        #endregion

        #region Byte arrays

        /// <summary>
        /// Read a fixed number of bytes from the stream
        /// </summary>
        /// <param name="count">The number of bytes to read</param>
        /// <returns></returns>
        public byte[] ReadBytes(long count)
        {
            AlignToByte();
            return Take(CheckCount(count)).ToArray();
        }

        /// <summary>
        /// Read a fixed number of bytes from the stream
        /// </summary>
        /// <param name="count">The number of bytes to read</param>
        /// <returns></returns>
        public byte[] ReadBytes(ulong count)
        {
            AlignToByte();
            if (count > Int32.MaxValue)
                throw new ArgumentOutOfRangeException("requested " + count + " bytes, while only non-negative int32 amount of bytes possible");
            return Take((int) count).ToArray();
        }

        /// <summary>
        /// Read bytes from the stream in little endian format and convert them to the endianness of the current platform
        /// </summary>
        /// <param name="count">The number of bytes to read</param>
        /// <returns>An array of bytes that matches the endianness of the current platform</returns>
        protected byte[] ReadBytesNormalisedLittleEndian(int count)
        {
            byte[] bytes = ReadBytes(count);
            if (!BitConverter.IsLittleEndian) Array.Reverse(bytes);
            return bytes;
        }

        /// <summary>
        /// Read bytes from the stream in big endian format and convert them to the endianness of the current platform
        /// </summary>
        /// <param name="count">The number of bytes to read</param>
        /// <returns>An array of bytes that matches the endianness of the current platform</returns>
        protected byte[] ReadBytesNormalisedBigEndian(int count)
        {
            byte[] bytes = ReadBytes(count);
            if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
            return bytes;
        }

        /// <summary>
        /// Read all the remaining bytes from the stream until the end is reached
        /// </summary>
        /// <returns></returns>
        public byte[] ReadBytesFull()
        {
            AlignToByte();
            return ReadBytes(Length - _pos);
        }

        /// <summary>
        /// Read a terminated string from the stream
        /// </summary>
        /// <param name="term">The string terminator value</param>
        /// <param name="includeTerm">True to include the terminator in the returned string</param>
        /// <param name="consumeTerm">True to consume the terminator byte before returning</param>
        /// <param name="eosError">True to throw an error when the EOS was reached before the terminator</param>
        /// <returns></returns>
        public byte[] ReadBytesTerm(byte term, bool includeTerm, bool consumeTerm, bool eosError)
        {
            AlignToByte();
            ReadOnlySpan<byte> rest = Remaining;
            int i = rest.IndexOf(term);
            if (i < 0)
            {
                if (_pos + rest.Length < Length)
                    throw new NotSupportedException("no terminator within the next " + rest.Length + " bytes, the most a byte array can hold");
                if (eosError) throw new EndOfStreamException(string.Format("End of stream reached, but no terminator `{0}` found", term));
                _pos += rest.Length;
                return rest.ToArray();
            }

            byte[] bytes = rest.Slice(0, includeTerm ? i + 1 : i).ToArray();
            _pos += consumeTerm ? i + 1 : i;
            return bytes;
        }

        public byte[] ReadBytesTermMulti(byte[] term, bool includeTerm, bool consumeTerm, bool eosError)
        {
            AlignToByte();
            int unitSize = term.Length;
            ReadOnlySpan<byte> rest = Remaining;
            int i = IndexOfAligned(rest, term);
            if (i < 0)
            {
                if (_pos + rest.Length < Length)
                    throw new NotSupportedException("no terminator within the next " + rest.Length + " bytes, the most a byte array can hold");
                if (eosError) throw new EndOfStreamException(string.Format("End of stream reached, but no terminator `{0}` found", Convert.ToHexString(term)));
                _pos += rest.Length;
                return rest.ToArray();
            }

            byte[] bytes = rest.Slice(0, includeTerm ? i + unitSize : i).ToArray();
            _pos += consumeTerm ? i + unitSize : i;
            return bytes;
        }

        /// <summary>
        /// Finds the first occurrence of <paramref name="term"/> that starts at a multiple of its
        /// length, i.e. the first unit of <c>term.Length</c> bytes that equals <paramref name="term"/>.
        /// </summary>
        /// <returns>Index of the occurrence, or <c>-1</c> if there is none.</returns>
        private static int IndexOfAligned(ReadOnlySpan<byte> src, ReadOnlySpan<byte> term)
        {
            int unitSize = term.Length;
            if (unitSize == 0)
                return 0;

            int from = 0;
            while (from < src.Length)
            {
                int found = src.Slice(from).IndexOf(term);
                if (found < 0)
                    return -1;
                int i = from + found;
                if (i % unitSize == 0)
                    return i;
                // misaligned match: resume at the next unit boundary after it
                from = (i / unitSize + 1) * unitSize;
            }
            return -1;
        }

        /// <summary>
        /// Read a specific set of bytes and assert that they are the same as an expected result
        /// </summary>
        /// <param name="expected">The expected result</param>
        /// <returns></returns>
        [Obsolete("use explicit \"if\" using ByteArrayCompare method instead")]
        public byte[] EnsureFixedContents(byte[] expected)
        {
            byte[] bytes = ReadBytes(expected.Length);

            if (!bytes.AsSpan().SequenceEqual(expected))
            {
                throw new Exception(string.Format("Expected bytes: {0} ({1} bytes), Instead got: {2} ({3} bytes)", Convert.ToBase64String(expected), expected.Length, Convert.ToBase64String(bytes), bytes.Length));
            }

            return bytes;
        }

        /// <summary>
        /// Strips trailing <paramref name="padByte"/> bytes. Returns <paramref name="src"/> itself
        /// if there is nothing to strip.
        /// </summary>
        public static byte[] BytesStripRight(byte[] src, byte padByte)
        {
            ReadOnlySpan<byte> stripped = src.AsSpan().TrimEnd(padByte);
            return stripped.Length == src.Length ? src : stripped.ToArray();
        }

        /// <summary>
        /// Cuts <paramref name="src"/> at the first <paramref name="term"/> byte. Returns
        /// <paramref name="src"/> itself if the result would be identical.
        /// </summary>
        public static byte[] BytesTerminate(byte[] src, byte term, bool includeTerm)
        {
            int newLen = src.AsSpan().IndexOf(term);
            if (newLen < 0)
                return src;
            if (includeTerm)
                newLen++;
            return newLen == src.Length ? src : src.AsSpan(0, newLen).ToArray();
        }

        /// <summary>
        /// Cuts <paramref name="src"/> at the first <paramref name="term"/> unit aligned to the
        /// terminator length. Returns <paramref name="src"/> itself if the result would be identical.
        /// </summary>
        public static byte[] BytesTerminateMulti(byte[] src, byte[] term, bool includeTerm)
        {
            int unitSize = term.Length;
            if (unitSize == 0) {
                return Array.Empty<byte>();
            }
            int newLen = IndexOfAligned(src, term);
            if (newLen < 0)
                return src;
            if (includeTerm)
                newLen += unitSize;
            return newLen == src.Length ? src : src.AsSpan(0, newLen).ToArray();
        }

        #endregion

        #region Byte array processing

        /// <summary>
        /// Performs XOR processing with given data, XORing every byte of the input with a single value.
        /// </summary>
        /// <param name="value">The data toe process</param>
        /// <param name="key">The key value to XOR with</param>
        /// <returns>Processed data</returns>
        public byte[] ProcessXor(byte[] value, int key)
        {
            byte k = (byte) key;
            byte[] result = GC.AllocateUninitializedArray<byte>(value.Length);
            ReadOnlySpan<byte> src = value;
            Span<byte> dst = result;
            int i = 0;
            if (Vector.IsHardwareAccelerated)
            {
                Vector<byte> keyVector = new Vector<byte>(k);
                for (; i <= src.Length - Vector<byte>.Count; i += Vector<byte>.Count)
                {
                    (new Vector<byte>(src.Slice(i)) ^ keyVector).CopyTo(dst.Slice(i));
                }
            }
            for (; i < src.Length; i++)
            {
                dst[i] = (byte) (src[i] ^ k);
            }
            return result;
        }

        /// <summary>
        /// Performs XOR processing with given data, XORing every byte of the input with a key
        /// array, repeating from the beginning of the key array if necessary
        /// </summary>
        /// <param name="value">The data toe process</param>
        /// <param name="key">The key array to XOR with</param>
        /// <returns>Processed data</returns>
        public byte[] ProcessXor(byte[] value, byte[] key)
        {
            if (key.Length == 1)
                return ProcessXor(value, key[0]);

            int keyLen = key.Length;
            byte[] result = GC.AllocateUninitializedArray<byte>(value.Length);
            for (int i = 0, j = 0; i < value.Length; i++)
            {
                result[i] = (byte)(value[i] ^ key[j]);
                if (++j == keyLen) j = 0;
            }
            return result;
        }

        /// <summary>
        /// Performs a circular left rotation shift for a given buffer by a given amount of bits.
        /// Pass a negative amount to rotate right.
        /// </summary>
        /// <param name="data">The data to rotate</param>
        /// <param name="amount">The number of bytes to rotate by</param>
        /// <param name="groupSize"></param>
        /// <returns></returns>
        public byte[] ProcessRotateLeft(byte[] data, int amount, int groupSize)
        {
            if (amount > 7 || amount < -7) throw new ArgumentException("Rotation of more than 7 cannot be performed.", "amount");
            if (amount < 0) amount += 8; // Rotation of -2 is the same as rotation of +6

            switch (groupSize)
            {
                case 1:
                    byte[] r = GC.AllocateUninitializedArray<byte>(data.Length);
                    ReadOnlySpan<byte> src = data;
                    Span<byte> dst = r;
                    int i = 0;
                    if (Vector.IsHardwareAccelerated)
                    {
                        for (; i <= src.Length - Vector<byte>.Count; i += Vector<byte>.Count)
                        {
                            Vector<byte> bits = new Vector<byte>(src.Slice(i));
                            (Vector.ShiftLeft(bits, amount) | Vector.ShiftRightLogical(bits, 8 - amount)).CopyTo(dst.Slice(i));
                        }
                    }
                    for (; i < src.Length; i++)
                    {
                        // https://stackoverflow.com/a/812039
                        dst[i] = (byte) ((src[i] << amount) | (src[i] >> (8 - amount)));
                    }
                    return r;
                default:
                    throw new NotImplementedException(string.Format("Unable to rotate a group of {0} bytes yet", groupSize));
            }
        }

        /// <summary>
        /// Inflates a deflated zlib byte stream
        /// </summary>
        /// <param name="data">The data to deflate</param>
        /// <returns>The deflated result</returns>
        public byte[] ProcessZlib(byte[] data)
        {
            // See RFC 1950 (https://tools.ietf.org/html/rfc1950)
            // zlib adds a header to DEFLATE streams - usually 2 bytes,
            // but can be 6 bytes if FDICT is set.
            // There's also 4 checksum bytes at the end of the stream.

            byte zlibCmf = data[0];
            if ((zlibCmf & 0x0F) != 0x08) throw new NotSupportedException("Only the DEFLATE algorithm is supported for zlib data.");

            const int zlibFooter = 4;
            int zlibHeader = 2;

            // If the FDICT bit (0x20) is 1, then the 4-byte dictionary is included in the header, we need to skip it
            byte zlibFlg = data[1];
            if ((zlibFlg & 0x20) == 0x20) zlibHeader += 4;

            using (MemoryStream ms = new MemoryStream(data, zlibHeader, data.Length - (zlibHeader + zlibFooter)))
            {
                using (DeflateStream ds = new DeflateStream(ms, CompressionMode.Decompress))
                {
                    using (MemoryStream target = new MemoryStream())
                    {
                        ds.CopyTo(target);
                        return target.ToArray();
                    }
                }
            }
        }

        #endregion

        #region Misc utility methods

        /// <summary>
        /// Performs modulo operation between two integers.
        /// </summary>
        /// <remarks>
        /// This method is required because C# lacks a "true" modulo
        /// operator, the % operator rather being the "remainder"
        /// operator. We want mod operations to always be positive.
        /// </remarks>
        /// <param name="a">The value to be divided</param>
        /// <param name="b">The value to divide by. Must be greater than zero.</param>
        /// <returns>The result of the modulo operation. Will always be positive.</returns>
        public static int Mod(int a, int b)
        {
            if (b <= 0) throw new ArgumentException("Divisor of mod operation must be greater than zero.", "b");
            int r = a % b;
            if (r < 0) r += b;
            return r;
        }

        /// <summary>
        /// Performs modulo operation between two integers.
        /// </summary>
        /// <remarks>
        /// This method is required because C# lacks a "true" modulo
        /// operator, the % operator rather being the "remainder"
        /// operator. We want mod operations to always be positive.
        /// </remarks>
        /// <param name="a">The value to be divided</param>
        /// <param name="b">The value to divide by. Must be greater than zero.</param>
        /// <returns>The result of the modulo operation. Will always be positive.</returns>
        public static long Mod(long a, long b)
        {
            if (b <= 0) throw new ArgumentException("Divisor of mod operation must be greater than zero.", "b");
            long r = a % b;
            if (r < 0) r += b;
            return r;
        }

        /// <summary>
        /// Compares two byte arrays in lexicographical order.
        /// </summary>
        /// <returns>negative number if a is less than b, <c>0</c> if a is equal to b, positive number if a is greater than b.</returns>
        /// <param name="a">First byte array to compare</param>
        /// <param name="b">Second byte array to compare.</param>
        public static int ByteArrayCompare(byte[] a, byte[] b)
        {
            if (a == b)
                return 0;
            return a.AsSpan().SequenceCompareTo(b);
        }

        /// <summary>
        /// Reverses the string, Unicode-aware.
        /// </summary>
        public static string StringReverse(string s)
        {
            return string.Create(s.Length, s, static (dst, src) =>
            {
                ReadOnlySpan<char> rest = src;
                int end = dst.Length;
                while (!rest.IsEmpty)
                {
                    int len = StringInfo.GetNextTextElementLength(rest);
                    end -= len;
                    rest.Slice(0, len).CopyTo(dst.Slice(end));
                    rest = rest.Slice(len);
                }
            });
        }

        #endregion

        #region IDisposable

        /// <summary>
        /// Disposes the <see cref="Stream"/> this KaitaiStream was created from, if any, and
        /// unmaps a memory-mapped file (see <see cref="MapFile"/>). Data read into managed memory
        /// stays readable.
        /// </summary>
        public void Dispose()
        {
            Extension ext = _ext;
            if (ext != null)
            {
                ext.OwnedRegion?.Dispose();
                ext.OwnedRegion = null;
                ext.OwnedStream?.Dispose();
                ext.OwnedStream = null;
            }
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Same as <see cref="Dispose"/>.
        /// </summary>
        public void Close()
        {
            Dispose();
        }

        #endregion

        #region Stream view

        /// <summary>
        /// The <see cref="Stream"/> returned by <see cref="BaseStream"/>: reads and seeks go
        /// straight to the owning KaitaiStream's data and position.
        /// </summary>
        private sealed class StreamView : Stream
        {
            private readonly KaitaiStream _io;

            public StreamView(KaitaiStream io)
            {
                _io = io;
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => _io.Length;

            public override long Position
            {
                get => _io._pos;
                set => Seek(value, SeekOrigin.Begin);
            }

            public override int Read(Span<byte> buffer)
            {
                long available = _io.Length - _io._pos;
                if (available <= 0 || buffer.IsEmpty)
                    return 0;
                int n = (int) Math.Min(buffer.Length, available);
                _io.Take(n).CopyTo(buffer);
                return n;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                ValidateBufferArguments(buffer, offset, count);
                return Read(buffer.AsSpan(offset, count));
            }

            public override int ReadByte()
            {
                return _io._pos < _io.Length ? _io.Take(1)[0] : -1;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                long position = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _io._pos + offset,
                    SeekOrigin.End => _io.Length + offset,
                    _ => throw new ArgumentException("Invalid seek origin.", nameof(origin)),
                };
                if (position < 0)
                    throw new IOException("An attempt was made to move the position before the beginning of the stream.");
                _io._pos = position;
                return position;
            }

            public override void Flush()
            {
            }

            public override void SetLength(long value) => throw new NotSupportedException("Stream does not support writing.");
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Stream does not support writing.");
        }

        #endregion
    }
}
