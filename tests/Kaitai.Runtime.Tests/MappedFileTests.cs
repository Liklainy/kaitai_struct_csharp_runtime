using System.Diagnostics;
using System.Runtime.InteropServices;
using NUnit.Framework;

namespace Kaitai.Runtime.Tests
{
    [TestFixture]
    public class MappedFileTests
    {
        private string _path;
        private byte[] _data;

        [SetUp]
        public void SetUp()
        {
            _data = new byte[5000];
            new Random(42).NextBytes(_data);
            for (int i = 0; i < _data.Length; i += 37) _data[i] = 0; // terminators
            _path = Path.GetTempFileName();
            File.WriteAllBytes(_path, _data);
        }

        [TearDown]
        public void TearDown()
        {
            KaitaiStream.MaxMemoryLength = int.MaxValue;
            File.Delete(_path);
        }

        [Test]
        public void MappedStreamReadsLikeInMemoryStream()
        {
            using KaitaiStream mapped = KaitaiStream.MapFile(_path);
            Assert.That(MemoryMarshal.TryGetArray(mapped.AsMemory(), out _), Is.False, "data must come from the mapping, not a copy");
            AssertSameReads(new KaitaiStream(_data), mapped);
        }

        [Test]
        public void MappedStreamBeyondMemoryLimitReadsLikeInMemoryStream()
        {
            // pretend ReadOnlyMemory could only hold 1000 bytes, so the 5000-byte file needs the large-file path
            KaitaiStream.MaxMemoryLength = 1000;
            using KaitaiStream mapped = KaitaiStream.MapFile(_path);
            Assert.Throws<NotSupportedException>(() => mapped.AsMemory());
            AssertSameReads(new KaitaiStream(_data), mapped);
        }

        [Test]
        public void SubstreamsOfMappedStreamDoNotCopy()
        {
            KaitaiStream.MaxMemoryLength = 1000;
            using KaitaiStream mapped = KaitaiStream.MapFile(_path);
            mapped.Seek(3000);
            KaitaiStream sub = mapped.Substream(1500);

            Assert.That(sub.Size, Is.EqualTo(1500));
            Assert.That(MemoryMarshal.TryGetArray(sub.AsMemory(), out _), Is.False);
            Assert.That(sub.AsMemory().ToArray(), Is.EqualTo(_data.AsSpan(3000, 1500).ToArray()));
            Assert.That(sub.Substream(10).ReadBytesFull(), Is.EqualTo(_data.AsSpan(3000, 10).ToArray()));
        }

        [Test]
        public void DisposeUnmapsAndReleasesFile()
        {
            KaitaiStream mapped = KaitaiStream.MapFile(_path);
            KaitaiStream sub = mapped.Substream(100);
            ReadOnlyMemory<byte> memory = mapped.ReadBytesAsMemory(100);

            mapped.Dispose();

            Assert.Throws<ObjectDisposedException>(() => mapped.ReadU1());
            Assert.Throws<ObjectDisposedException>(() => sub.ReadU1());
            Assert.Throws<ObjectDisposedException>(() => _ = memory.Span);
            File.Delete(_path); // fails on Windows while the file is still mapped
            Assert.That(File.Exists(_path), Is.False);
        }

        [Test]
        public void EmptyFileCanBeMapped()
        {
            File.WriteAllBytes(_path, Array.Empty<byte>());
            using KaitaiStream mapped = KaitaiStream.MapFile(_path);
            Assert.That(mapped.Size, Is.EqualTo(0));
            Assert.That(mapped.IsEof, Is.True);
        }

        [Test]
        public void FileConstructorKeepsSmallFilesInManagedMemory()
        {
            KaitaiStream io = new KaitaiStream(_path);
            Assert.That(MemoryMarshal.TryGetArray(io.AsMemory(), out _), Is.True);
            File.Delete(_path);
        }

        /// <summary>
        /// Real file larger than a byte array can hold. Creates a 3 GiB sparse file (uses almost no
        /// disk space on NTFS), so it is opt-in: run with <c>--filter Name=FileLargerThan2GiB</c>.
        /// </summary>
        [Test, Explicit("creates a 3 GiB sparse file")]
        public void FileLargerThan2GiB()
        {
            const long size = 3L << 30;
            using (FileStream fs = new FileStream(_path, FileMode.Create, FileAccess.Write))
            {
                if (OperatingSystem.IsWindows())
                    Process.Start(new ProcessStartInfo("fsutil", $"sparse setflag \"{_path}\"") { UseShellExecute = false, CreateNoWindow = true })!.WaitForExit();
                fs.SetLength(size);
                fs.Position = (2L << 30) - 2; // straddle the 2 GiB mark
                fs.Write(new byte[] { 0x12, 0x34, 0x56, 0x78 });
                fs.Position = size - 4;
                fs.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });
            }

            foreach (Func<KaitaiStream> open in new Func<KaitaiStream>[]
            {
                () => new KaitaiStream(_path),
                () => new KaitaiStream(new FileStream(_path, FileMode.Open, FileAccess.Read)),
            })
            {
                using KaitaiStream io = open();
                Assert.That(io.Size, Is.EqualTo(size));
                Assert.Throws<NotSupportedException>(() => io.AsMemory());

                io.Seek((2L << 30) - 2);
                Assert.That(io.ReadU4be(), Is.EqualTo(0x12345678));

                io.Seek((2L << 30) - 4);
                KaitaiStream sub = io.Substream(8);
                Assert.That(sub.ReadU8be(), Is.EqualTo(0x0000_1234_5678_0000UL));

                io.Seek(size - 4);
                Assert.That(io.ReadU4be(), Is.EqualTo(0xDEADBEEF));
                Assert.That(io.IsEof, Is.True);
                Assert.Throws<EndOfStreamException>(() => io.ReadU1());

                io.Seek(0);
                Assert.Throws<ArgumentOutOfRangeException>(() => io.ReadBytesFull());
            }
        }

        /// <summary>Applies the same random reads to both streams and requires identical outcomes.</summary>
        private static void AssertSameReads(KaitaiStream expected, KaitaiStream actual)
        {
            Random rng = new Random(7);
            for (int step = 0; step < 3000; step++)
            {
                Func<KaitaiStream, object> op;
                string name;
                switch (rng.Next(9))
                {
                    case 0: name = "ReadU1"; op = s => s.ReadU1(); break;
                    case 1: name = "ReadU4be"; op = s => s.ReadU4be(); break;
                    case 2: name = "ReadS8le"; op = s => s.ReadS8le(); break;
                    case 3: { int n = rng.Next(1, 65); name = $"ReadBitsIntLe({n})"; op = s => s.ReadBitsIntLe(n); break; }
                    case 4: { int n = rng.Next(0, 300); name = $"ReadBytes({n})"; op = s => s.ReadBytes(n); break; }
                    case 5: { int n = rng.Next(0, 300); name = $"Substream({n})"; op = s => s.Substream(n).ReadBytesFull(); break; }
                    case 6: name = "ReadBytesTerm"; op = s => s.ReadBytesTerm(0, false, true, false); break;
                    case 7: name = "ReadBytesTermMulti"; op = s => s.ReadBytesTermMulti(new byte[] { 0, 0 }, true, true, false); break;
                    default: { long p = rng.Next(0, 5100); name = $"Seek({p})"; op = s => { s.Seek(p); return p; }; break; }
                }

                string ctx = $"step {step}, {name}, pos {expected.Pos}";
                object e = Capture(() => op(expected));
                object a = Capture(() => op(actual));
                if (e is Exception ee)
                {
                    Assert.That(a, Is.InstanceOf(ee.GetType()), ctx);
                    expected.Seek(0);
                    actual.Seek(0);
                    continue;
                }
                Assert.That(a, Is.EqualTo(e), ctx);
                Assert.That(actual.Pos, Is.EqualTo(expected.Pos), ctx);
                Assert.That(actual.IsEof, Is.EqualTo(expected.IsEof), ctx);
            }
            Assert.That(actual.Size, Is.EqualTo(expected.Size));
        }

        private static object Capture(Func<object> f)
        {
            try
            {
                return f();
            }
            catch (Exception e)
            {
                return e;
            }
        }
    }
}
