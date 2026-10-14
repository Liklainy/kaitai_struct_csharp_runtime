using System.IO.Compression;
using NUnit.Framework;
using New = Kaitai.KaitaiStream;
using Old = KaitaiOrig.KaitaiStream;

namespace Kaitai.Runtime.Tests
{
    /// <summary>
    /// Runs the same random operations against the original BinaryReader-based stream and the
    /// memory-based one, and requires identical results, positions and exception types.
    /// </summary>
    [TestFixture]
    public class DifferentialTests
    {
        private const int Seeds = 3000;
        private const int StepsPerSeed = 40;

        private sealed record Op(string Name, Func<Old, object> OnOld, Func<New, object> OnNew);

        [Test]
        public void RandomReadSequencesMatchOriginal()
        {
            for (int seed = 0; seed < Seeds; seed++)
            {
                Random rng = new Random(seed);
                byte[] data = RandomData(rng, rng.Next(0, 80));
                Old oldStream = new Old(data);
                New newStream = new New(data);

                for (int step = 0; step < StepsPerSeed; step++)
                {
                    Op op = RandomOp(rng, data);
                    string ctx = $"seed {seed}, step {step}, {op.Name}, pos {oldStream.Pos}/{data.Length}";

                    object expected = Capture(() => op.OnOld(oldStream));
                    object actual = Capture(() => op.OnNew(newStream));

                    if (expected is Exception expectedEx)
                    {
                        Assert.That(actual, Is.InstanceOf<Exception>(), ctx + ": original threw " + expectedEx.GetType().Name);
                        AssertCompatibleException(expectedEx, (Exception) actual, op.Name, ctx);
                        break; // the original may have consumed part of the input before throwing
                    }

                    Assert.That(actual, Is.Not.InstanceOf<Exception>(), ctx + ": " + actual);
                    Assert.That(actual, Is.EqualTo(expected), ctx);
                    Assert.That(newStream.Pos, Is.EqualTo(oldStream.Pos), ctx + ": Pos");
                    Assert.That(newStream.IsEof, Is.EqualTo(oldStream.IsEof), ctx + ": IsEof");
                }
            }
        }

        private static Op RandomOp(Random rng, byte[] data)
        {
            switch (rng.Next(27))
            {
                case 0: return new Op("ReadU1", s => s.ReadU1(), s => s.ReadU1());
                case 1: return new Op("ReadS1", s => s.ReadS1(), s => s.ReadS1());
                case 2: return new Op("ReadU2be", s => s.ReadU2be(), s => s.ReadU2be());
                case 3: return new Op("ReadU2le", s => s.ReadU2le(), s => s.ReadU2le());
                case 4: return new Op("ReadS2be", s => s.ReadS2be(), s => s.ReadS2be());
                case 5: return new Op("ReadS2le", s => s.ReadS2le(), s => s.ReadS2le());
                case 6: return new Op("ReadU4be", s => s.ReadU4be(), s => s.ReadU4be());
                case 7: return new Op("ReadS4le", s => s.ReadS4le(), s => s.ReadS4le());
                case 8: return new Op("ReadU8le", s => s.ReadU8le(), s => s.ReadU8le());
                case 9: return new Op("ReadS8be", s => s.ReadS8be(), s => s.ReadS8be());
                case 10: return new Op("ReadF4be", s => BitConverter.SingleToInt32Bits(s.ReadF4be()), s => BitConverter.SingleToInt32Bits(s.ReadF4be()));
                case 11: return new Op("ReadF4le", s => BitConverter.SingleToInt32Bits(s.ReadF4le()), s => BitConverter.SingleToInt32Bits(s.ReadF4le()));
                case 12: return new Op("ReadF8be", s => BitConverter.DoubleToInt64Bits(s.ReadF8be()), s => BitConverter.DoubleToInt64Bits(s.ReadF8be()));
                case 13: return new Op("ReadF8le", s => BitConverter.DoubleToInt64Bits(s.ReadF8le()), s => BitConverter.DoubleToInt64Bits(s.ReadF8le()));
                case 14:
                case 15:
                {
                    int n = rng.Next(1, 65);
                    return new Op($"ReadBitsIntBe({n})", s => s.ReadBitsIntBe(n), s => s.ReadBitsIntBe(n));
                }
                case 16:
                case 17:
                {
                    int n = rng.Next(1, 65);
                    return new Op($"ReadBitsIntLe({n})", s => s.ReadBitsIntLe(n), s => s.ReadBitsIntLe(n));
                }
                case 18:
                {
                    long n = rng.Next(-1, 12);
                    return new Op($"ReadBytes({n})", s => s.ReadBytes(n), s => s.ReadBytes(n));
                }
                case 19:
                {
                    ulong n = (ulong) rng.Next(0, 12);
                    return new Op($"ReadBytes({n}UL)", s => s.ReadBytes(n), s => s.ReadBytes(n));
                }
                case 20: return new Op("ReadBytesFull", s => s.ReadBytesFull(), s => s.ReadBytesFull());
                case 21:
                case 22:
                {
                    byte term = PickByte(rng, data);
                    bool include = rng.Next(2) == 0, consume = rng.Next(2) == 0, eosError = rng.Next(2) == 0;
                    return new Op($"ReadBytesTerm({term}, {include}, {consume}, {eosError})",
                        s => s.ReadBytesTerm(term, include, consume, eosError),
                        s => s.ReadBytesTerm(term, include, consume, eosError));
                }
                case 23:
                {
                    byte[] term = PickTerm(rng, data, rng.Next(1, 5));
                    bool include = rng.Next(2) == 0, consume = rng.Next(2) == 0, eosError = rng.Next(2) == 0;
                    return new Op($"ReadBytesTermMulti([{Convert.ToHexString(term)}], {include}, {consume}, {eosError})",
                        s => s.ReadBytesTermMulti(term, include, consume, eosError),
                        s => s.ReadBytesTermMulti(term, include, consume, eosError));
                }
                case 24:
                {
                    long p = rng.Next(-2, data.Length + 5);
                    return new Op($"Seek({p})", s => { s.Seek(p); return p; }, s => { s.Seek(p); return p; });
                }
                case 25: return new Op("AlignToByte", s => { s.AlignToByte(); return 0; }, s => { s.AlignToByte(); return 0; });
                default: return new Op("Size", s => s.Size, s => s.Size);
            }
        }

        private static void AssertCompatibleException(Exception expected, Exception actual, string opName, string ctx)
        {
            // The original indexes past a short buffer when bit reads hit EOF; the new stream reports EOF.
            if (opName.StartsWith("ReadBitsInt") && expected is IndexOutOfRangeException)
            {
                Assert.That(actual, Is.InstanceOf<EndOfStreamException>(), ctx);
                return;
            }
            Assert.That(actual.GetType(), Is.EqualTo(expected.GetType()), ctx + ": " + actual.Message);
        }

        [Test]
        public void StaticHelpersMatchOriginal()
        {
            Old oldStream = new Old(Array.Empty<byte>());
            New newStream = new New(Array.Empty<byte>());

            for (int seed = 0; seed < Seeds; seed++)
            {
                Random rng = new Random(seed);
                // lengths cross Vector<byte>.Count boundaries (16/32/64)
                byte[] src = RandomData(rng, rng.Next(0, 200));
                string ctx = $"seed {seed}, length {src.Length}";

                byte pad = PickByte(rng, src);
                Assert.That(New.BytesStripRight(src, pad), Is.EqualTo(Old.BytesStripRight(src, pad)), ctx + ": BytesStripRight");

                byte term = PickByte(rng, src);
                bool include = rng.Next(2) == 0;
                Assert.That(New.BytesTerminate(src, term, include), Is.EqualTo(Old.BytesTerminate(src, term, include)), ctx + ": BytesTerminate");

                byte[] multi = PickTerm(rng, src, rng.Next(0, 5));
                Assert.That(New.BytesTerminateMulti(src, multi, include), Is.EqualTo(Old.BytesTerminateMulti(src, multi, include)),
                    ctx + $": BytesTerminateMulti([{Convert.ToHexString(multi)}], {include})");

                int key = rng.Next(-300, 300);
                Assert.That(newStream.ProcessXor(src, key), Is.EqualTo(oldStream.ProcessXor(src, key)), ctx + ": ProcessXor(int)");

                byte[] keyBytes = RandomData(rng, rng.Next(1, 6));
                Assert.That(newStream.ProcessXor(src, keyBytes), Is.EqualTo(oldStream.ProcessXor(src, keyBytes)), ctx + ": ProcessXor(byte[])");

                int amount = rng.Next(-7, 8);
                Assert.That(newStream.ProcessRotateLeft(src, amount, 1), Is.EqualTo(oldStream.ProcessRotateLeft(src, amount, 1)), ctx + $": ProcessRotateLeft({amount})");

                byte[] other = rng.Next(3) == 0 ? (byte[]) src.Clone() : RandomData(rng, rng.Next(0, 8));
                if (other.Length > 0 && rng.Next(2) == 0) Array.Resize(ref other, Math.Min(other.Length, src.Length));
                Assert.That(Math.Sign(New.ByteArrayCompare(src, other)), Is.EqualTo(Math.Sign(Old.ByteArrayCompare(src, other))), ctx + ": ByteArrayCompare");
            }
        }

        [Test]
        public void ProcessZlibMatchesOriginal()
        {
            Random rng = new Random(1);
            foreach (int length in new[] { 0, 1, 100, 70000 })
            {
                byte[] plain = RandomData(rng, length);
                MemoryStream compressed = new MemoryStream();
                using (ZLibStream z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
                    z.Write(plain);
                // ZLibStream writes nothing at all for empty input; use the canonical empty zlib stream
                byte[] zlib = length == 0 ? new byte[] { 0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01 } : compressed.ToArray();

                byte[] expected = new Old(Array.Empty<byte>()).ProcessZlib(zlib);
                Assert.That(expected, Is.EqualTo(plain));
                Assert.That(new New(Array.Empty<byte>()).ProcessZlib(zlib), Is.EqualTo(expected));
            }
        }

        [TestCase("")]
        [TestCase("abc")]
        [TestCase("Ünïcödé")]
        [TestCase("éà")] // combining marks stay attached to their base letter
        [TestCase("a\U0001F600b\U0001F44D\U0001F3FDc")] // surrogate pairs, emoji modifier
        [TestCase("\U0001F468‍\U0001F469‍\U0001F467x")] // ZWJ sequence
        [TestCase("\r\nab")]
        public void StringReverseMatchesOriginal(string s)
        {
            Assert.That(New.StringReverse(s), Is.EqualTo(Old.StringReverse(s)));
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

        /// <summary>Random bytes, biased towards a few values so terminators actually occur.</summary>
        private static byte[] RandomData(Random rng, int length)
        {
            byte[] data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                data[i] = rng.Next(3) == 0 ? (byte) rng.Next(256) : (byte) (rng.Next(3) switch { 0 => 0, 1 => 1, _ => 0xFF });
            }
            return data;
        }

        private static byte PickByte(Random rng, byte[] data)
        {
            return data.Length > 0 && rng.Next(4) != 0 ? data[rng.Next(data.Length)] : (byte) rng.Next(256);
        }

        /// <summary>A terminator copied from <paramref name="data"/> (at any alignment) or made up.</summary>
        private static byte[] PickTerm(Random rng, byte[] data, int length)
        {
            if (data.Length >= length && rng.Next(4) != 0)
            {
                return data.AsSpan(rng.Next(data.Length - length + 1), length).ToArray();
            }
            return RandomData(rng, length);
        }
    }
}
