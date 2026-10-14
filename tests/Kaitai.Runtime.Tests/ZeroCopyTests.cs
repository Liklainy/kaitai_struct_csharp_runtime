using System.Runtime.InteropServices;
using NUnit.Framework;

namespace Kaitai.Runtime.Tests
{
    [TestFixture]
    public class ZeroCopyTests
    {
        private static readonly byte[] Data = { 0x00, 0x00, 0x00, 0x04, 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03 };

        /// <summary>Asserts that <paramref name="memory"/> is a window into <paramref name="array"/> at <paramref name="offset"/>.</summary>
        private static void AssertSharesArray(ReadOnlyMemory<byte> memory, byte[] array, int offset, int length)
        {
            Assert.That(MemoryMarshal.TryGetArray(memory, out ArraySegment<byte> segment), Is.True);
            Assert.That(segment.Array, Is.SameAs(array));
            Assert.That(segment.Offset, Is.EqualTo(offset));
            Assert.That(segment.Count, Is.EqualTo(length));
        }

        [Test]
        public void SubstreamIsAWindowWithItsOwnPositionAndEof()
        {
            KaitaiStream io = new KaitaiStream(Data);
            uint len = io.ReadU4be();
            KaitaiStream sub = io.Substream(len);

            Assert.That(io.Pos, Is.EqualTo(8));
            Assert.That(sub.Pos, Is.EqualTo(0));
            Assert.That(sub.Size, Is.EqualTo(4));
            AssertSharesArray(sub.AsMemory(), Data, 4, 4);

            Assert.That(sub.ReadU2be(), Is.EqualTo(0xDEAD));
            Assert.That(sub.IsEof, Is.False);
            Assert.That(sub.ReadU2be(), Is.EqualTo(0xBEEF));
            Assert.That(sub.IsEof, Is.True);
            Assert.Throws<EndOfStreamException>(() => sub.ReadU1(), "the parent's remaining bytes must not be visible");

            Assert.That(io.ReadU1(), Is.EqualTo(0x01));
        }

        [Test]
        public void NestedSubstreamsShareTheRootArray()
        {
            KaitaiStream io = new KaitaiStream(Data);
            io.Seek(4);
            KaitaiStream outer = io.Substream(6);
            outer.ReadU1();
            KaitaiStream inner = outer.Substream(3);

            AssertSharesArray(inner.AsMemory(), Data, 5, 3);
            Assert.That(inner.ReadBytesFull(), Is.EqualTo(new byte[] { 0xAD, 0xBE, 0xEF }));
            Assert.That(outer.Pos, Is.EqualTo(4));
        }

        [Test]
        public void SubstreamPastEndThrowsAndDoesNotMove()
        {
            KaitaiStream io = new KaitaiStream(Data);
            io.Seek(8);
            Assert.Throws<EndOfStreamException>(() => io.Substream(4));
            Assert.That(io.Pos, Is.EqualTo(8));
            Assert.Throws<ArgumentOutOfRangeException>(() => io.Substream(-1));
        }

        [Test]
        public void SubstreamAlignsToByte()
        {
            KaitaiStream io = new KaitaiStream(Data);
            io.Seek(4);
            io.ReadBitsIntBe(3);
            KaitaiStream sub = io.Substream(2);
            Assert.That(sub.ReadU2be(), Is.EqualTo(0xADBE), "the rest of the partially read byte 0xDE is skipped, like for any byte-aligned read");
        }

        [Test]
        public void ReadBytesAsMemoryAndSpanDoNotCopy()
        {
            KaitaiStream io = new KaitaiStream(Data);
            io.Seek(4);
            ReadOnlyMemory<byte> memory = io.ReadBytesAsMemory(2);
            AssertSharesArray(memory, Data, 4, 2);
            Assert.That(io.Pos, Is.EqualTo(6));

            ReadOnlySpan<byte> span = io.ReadBytesAsSpan(2);
            Assert.That(span.ToArray(), Is.EqualTo(new byte[] { 0xBE, 0xEF }));
            Assert.That(io.Pos, Is.EqualTo(8));

            AssertSharesArray(io.ReadBytesFullAsMemory(), Data, 8, 3);
            Assert.That(io.IsEof, Is.True);
            Assert.Throws<EndOfStreamException>(() => io.ReadBytesAsMemory(1));
        }

        [Test]
        public void ReadOnlyMemoryConstructorUsesSliceRelativePositions()
        {
            KaitaiStream io = new KaitaiStream(new ReadOnlyMemory<byte>(Data, 4, 4));
            Assert.That(io.Size, Is.EqualTo(4));
            Assert.That(io.ReadU4be(), Is.EqualTo(0xDEADBEEF));
            Assert.That(io.IsEof, Is.True);
        }

        [Test]
        public void ByteArrayConstructorDoesNotCopy()
        {
            AssertSharesArray(new KaitaiStream(Data).AsMemory(), Data, 0, Data.Length);
        }

        [Test]
        public void ExposableMemoryStreamIsWrappedWithoutCopy()
        {
            byte[] buffer = new byte[32];
            Data.CopyTo(buffer, 2);
            MemoryStream ms = new MemoryStream(buffer, 2, Data.Length, writable: false, publiclyVisible: true);
            ms.Position = 4;

            KaitaiStream io = new KaitaiStream(ms);
            Assert.That(io.Pos, Is.EqualTo(4), "positions stay those of the source stream");
            Assert.That(io.Size, Is.EqualTo(Data.Length));
            AssertSharesArray(io.AsMemory(), buffer, 2, Data.Length);
            Assert.That(io.ReadU4be(), Is.EqualTo(0xDEADBEEF));
        }

        [Test]
        public void NonExposableMemoryStreamIsCopiedKeepingPosition()
        {
            MemoryStream ms = new MemoryStream(Data);
            ms.Position = 4;
            KaitaiStream io = new KaitaiStream(ms);

            Assert.That(io.Pos, Is.EqualTo(4));
            Assert.That(io.Size, Is.EqualTo(Data.Length));
            Assert.That(io.ReadU4be(), Is.EqualTo(0xDEADBEEF));
            Assert.That(ms.Position, Is.EqualTo(4), "source position is restored");
        }

        [Test]
        public void NonSeekableStreamIsReadFromCurrentPosition()
        {
            NonSeekableStream source = new NonSeekableStream(Data);
            source.ReadByte();
            KaitaiStream io = new KaitaiStream(source);

            Assert.That(io.Pos, Is.EqualTo(0));
            Assert.That(io.Size, Is.EqualTo(Data.Length - 1));
            Assert.That(io.ReadU1(), Is.EqualTo(0x00));
            Assert.That(io.ReadU2be(), Is.EqualTo(0x0004));
        }

        [Test]
        public void DisposeDisposesSourceStreamButDataStaysReadable()
        {
            NonSeekableStream source = new NonSeekableStream(Data);
            KaitaiStream io = new KaitaiStream(source);
            io.Dispose();

            Assert.That(source.Disposed, Is.True);
            Assert.That(io.ReadU4be(), Is.EqualTo(4));
        }

        [Test]
        public void FileConstructorReadsWholeFileAndReleasesIt()
        {
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllBytes(path, Data);
                KaitaiStream io = new KaitaiStream(path);
                File.Delete(path); // fails on Windows if the file were still open
                Assert.That(io.Size, Is.EqualTo(Data.Length));
                Assert.That(io.ReadU4be(), Is.EqualTo(4));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Test]
        public void SeekingPastEndIsAllowedButReadingThereIsNot()
        {
            KaitaiStream io = new KaitaiStream(Data);
            io.Seek(Data.Length + 10);
            Assert.That(io.IsEof, Is.True);
            Assert.That(io.Pos, Is.EqualTo(Data.Length + 10));
            Assert.Throws<EndOfStreamException>(() => io.ReadU1());
            Assert.Throws<IOException>(() => io.Seek(-1));
        }

        private sealed class NonSeekableStream : Stream
        {
            private readonly MemoryStream _inner;
            public bool Disposed { get; private set; }

            public NonSeekableStream(byte[] data) { _inner = new MemoryStream(data); }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() { }
            protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        }
    }
}
