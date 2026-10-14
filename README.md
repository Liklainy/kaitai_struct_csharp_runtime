# Kaitai Struct: runtime library for C# / .NET

[![NuGet version](https://img.shields.io/nuget/v/KaitaiStruct.Runtime.CSharp)](https://www.nuget.org/packages/KaitaiStruct.Runtime.CSharp/)
[![NuGet downloads](https://img.shields.io/nuget/dt/KaitaiStruct.Runtime.CSharp)](https://www.nuget.org/packages/KaitaiStruct.Runtime.CSharp/#:~:text=Total)

This library implements Kaitai Struct API for C#.

Kaitai Struct is a declarative language used for describe various binary
data structures, laid out in files or in memory: i.e. binary file
formats, network stream packet formats, etc.

Further reading:

* [About Kaitai Struct](https://kaitai.io/)
* [About API implemented in this library](https://doc.kaitai.io/stream_api.html)

## Zero-copy stream (.NET 10)

`KaitaiStream` reads from a single `ReadOnlyMemory<byte>` instead of wrapping a
`BinaryReader`. Integers and floats are decoded in place with `BinaryPrimitives` (no
allocation per read), and terminator searches use vectorized `IndexOf`. Code generated
by `ksc -t csharp` compiles against it unchanged.

Zero-copy additions:

* `KaitaiStream(ReadOnlyMemory<byte>)` wraps existing memory; `KaitaiStream(byte[])` no longer copies.
* `Substream(size)` returns a stream over the next `size` bytes that shares the parent's memory.
  `ksc` emits it for user types read with a plain `size:` once the C# generator supports
  zero-copy substreams (as it already does for Java, Python and Ruby).
* `ReadBytesAsMemory(n)`, `ReadBytesAsSpan(n)`, `ReadBytesFullAsMemory()` and `AsMemory()` return slices without copying.
* `KaitaiStream.MapFile(path)` memory-maps a file of any size. Disposing the stream unmaps it;
  later reads through it, its substreams or memory taken from them throw `ObjectDisposedException`.

Differences from the `BinaryReader`-based stream:

* Targets `net10.0` only.
* `KaitaiStream` no longer derives from `BinaryReader`, so the `BinaryReader` read methods are gone.
  `BaseStream` remains, as a read-only `Stream` that shares the KaitaiStream's position.
* `KaitaiStream(string file)` reads files that fit in a byte array into memory and closes them right
  away; larger files are memory-mapped.
* `KaitaiStream(Stream)` wraps a publicly visible `MemoryStream` buffer without copying, memory-maps a
  `FileStream` too large for a byte array, and reads any other stream into memory once.
* Bit reads past the end throw `EndOfStreamException` instead of `IndexOutOfRangeException`. A failed read no longer moves the position.
* `BytesStripRight`, `BytesTerminate` and `BytesTerminateMulti` return the input array itself when nothing needs to be cut.

## Licensing

MIT License

Copyright (c) 2016-2025 Kaitai Project

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
