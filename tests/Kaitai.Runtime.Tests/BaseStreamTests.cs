using NUnit.Framework;

namespace Kaitai.Runtime.Tests
{
    [TestFixture]
    public class BaseStreamTests
    {
        private static readonly byte[] Data = { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 };

        [Test]
        public void SharesPositionWithKaitaiStream()
        {
            KaitaiStream io = new KaitaiStream(Data);
            Stream baseStream = io.BaseStream;

            io.ReadU2be();
            Assert.That(baseStream.Position, Is.EqualTo(2));

            baseStream.Position = 5;
            Assert.That(io.Pos, Is.EqualTo(5));
            Assert.That(io.ReadU1(), Is.EqualTo(0x06));

            Assert.That(baseStream.ReadByte(), Is.EqualTo(0x07));
            Assert.That(io.Pos, Is.EqualTo(7));
        }

        [Test]
        public void ReadsUpToTheEnd()
        {
            KaitaiStream io = new KaitaiStream(Data);
            Stream baseStream = io.BaseStream;
            io.Seek(5);

            byte[] buffer = new byte[10];
            Assert.That(baseStream.Read(buffer, 1, 10 - 1), Is.EqualTo(3));
            Assert.That(buffer[1..4], Is.EqualTo(new byte[] { 0x06, 0x07, 0x08 }));
            Assert.That(baseStream.Read(buffer, 0, 10), Is.EqualTo(0));
            Assert.That(baseStream.ReadByte(), Is.EqualTo(-1));
            Assert.That(io.IsEof, Is.True);
        }

        [Test]
        public void SeeksAndReportsLength()
        {
            KaitaiStream io = new KaitaiStream(Data);
            Stream baseStream = io.BaseStream;

            Assert.That(baseStream.Length, Is.EqualTo(Data.Length));
            Assert.That(baseStream.Seek(-2, SeekOrigin.End), Is.EqualTo(6));
            Assert.That(baseStream.Seek(1, SeekOrigin.Current), Is.EqualTo(7));
            Assert.That(io.Pos, Is.EqualTo(7));
            Assert.Throws<IOException>(() => baseStream.Seek(-1, SeekOrigin.Begin));
        }

        [Test]
        public void IsReadOnly()
        {
            Stream baseStream = new KaitaiStream(Data).BaseStream;
            Assert.That(baseStream.CanRead, Is.True);
            Assert.That(baseStream.CanSeek, Is.True);
            Assert.That(baseStream.CanWrite, Is.False);
            Assert.Throws<NotSupportedException>(() => baseStream.WriteByte(0));
            Assert.Throws<NotSupportedException>(() => baseStream.SetLength(0));
        }

        [Test]
        public void WorksWithBinaryReader()
        {
            KaitaiStream io = new KaitaiStream(Data);
            io.ReadU1();
            using BinaryReader reader = new BinaryReader(io.BaseStream);
            Assert.That(reader.ReadUInt16(), Is.EqualTo(0x0302));
            Assert.That(io.Pos, Is.EqualTo(3));
        }
    }
}
