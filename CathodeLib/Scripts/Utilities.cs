using CATHODE;
using CATHODE.Scripting;
using CATHODE.ShaderTypes;
using CathodeLib.ArrayExtensions;
using K4os.Compression.LZ4;
using K4os.Compression.LZ4.Internal;
using K4os.Compression.LZ4.Streams;
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;
using static CATHODE.RenderableElements;
#if GODOT
using Godot;
using System.Numerics;
using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = Godot.Vector2;
using Vector3 = Godot.Vector3;
using Vector4 = Godot.Vector4;
using Color = Godot.Color;
#endif

namespace CathodeLib
{
    public static class Utilities
    {
        /// <summary>
        /// Read a single templated object
        /// </summary>
        public static T Consume<T>(BinaryReader reader, int offset)
        {
            reader.BaseStream.Position = offset;
            return Consume<T>(reader);
        }
        public static T Consume<T>(BinaryReader reader)
        {
            byte[] bytes = reader.ReadBytes(Marshal.SizeOf(typeof(T)));
            return Consume<T>(bytes);
        }
        public static T Consume<T>(byte[] bytes)
        {
            GCHandle handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            T theStructure = (T)Marshal.PtrToStructure(handle.AddrOfPinnedObject(), typeof(T));
            handle.Free();
            return theStructure;
        }

        /// <summary>
        /// Read a templated array
        /// </summary>
        public static T[] ConsumeArray<T>(BinaryReader reader, int count, int offset)
        {
            reader.BaseStream.Position = offset;
            return ConsumeArray<T>(reader, count);
        }
        public static T[] ConsumeArray<T>(BinaryReader reader, int count)
        {
            //Read in one go, where the stream can be put back if that doesn't work out: anything else (short of the end, a type
            //the marshaller refuses part-way) is read as it always was, element by element from where it started, so what
            //comes back, where the stream is left and what is thrown are all as they were
            if (count > 0 && reader.BaseStream.CanSeek)
            {
                long start = reader.BaseStream.Position;
                try
                {
                    //Where the bytes are the values as they sit in memory (see BlockCopy): the same array, without a buffer, a
                    //pin and a marshal per element - which, for the radiosity, model and texture tables, is a lot
                    if (BlockCopy<T>.Supported)
                    {
                        long total = (long)BlockCopy<T>.Size * count;
                        if (total <= int.MaxValue)
                        {
                            byte[] bytes = reader.ReadBytes((int)total);
                            if (bytes.Length == total)
                            {
                                T[] block = new T[count];
                                GCHandle handle = GCHandle.Alloc(block, GCHandleType.Pinned);
                                try { Marshal.Copy(bytes, 0, handle.AddrOfPinnedObject(), bytes.Length); }
                                finally { handle.Free(); }
                                return block;
                            }
                        }
                    }
                    //Marshalled still (a class laid out sequentially, or a struct a byte copy wouldn't match), but read in one go
                    //and pinned once: each element is marshalled from where it lies, not read into a buffer of its own and pinned
                    else
                    {
                        int size = Marshal.SizeOf(typeof(T));
                        long total = (long)size * count;
                        if (size > 0 && total <= int.MaxValue)
                        {
                            byte[] bytes = reader.ReadBytes((int)total);
                            if (bytes.Length == total)
                            {
                                T[] marshalled = new T[count];
                                GCHandle handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                                try
                                {
                                    IntPtr first = handle.AddrOfPinnedObject();
                                    for (int i = 0; i < count; i++)
                                        marshalled[i] = (T)Marshal.PtrToStructure(first + i * size, typeof(T));
                                }
                                finally
                                {
                                    handle.Free();
                                }
                                return marshalled;
                            }
                        }
                    }
                }
                catch
                {
                }
                reader.BaseStream.Position = start;
            }

            T[] toReturn = new T[count];
            for (int i = 0; i < count; i++) toReturn[i] = Consume<T>(reader);
            return toReturn;
        }

        /// <summary>
        /// Whether whole arrays of T can be copied as bytes, in one go, instead of marshalled an element at a time - giving
        /// exactly what the marshaller would. That needs a struct of plain numbers with its fields laid out back to back:
        /// pinnable (no references, bool or char, which marshal differently to how they sit in memory), its array stride
        /// what Marshal.SizeOf says, and no padding (the marshaller leaves a struct's padding zeroed on a read, where a copy
        /// would bring the file's bytes into it, and those would then be written back out).
        /// </summary>
        private static class BlockCopy<T>
        {
            public static readonly bool Supported;
            public static readonly int Size;

            static BlockCopy()
            {
                try
                {
                    Type type = typeof(T);
                    if (!type.IsValueType || type.IsEnum || type == typeof(bool) || type == typeof(char) || type.IsGenericType)
                        return;
                    Size = Marshal.SizeOf(type);
                    T[] probe = new T[2];
                    GCHandle handle = GCHandle.Alloc(probe, GCHandleType.Pinned);
                    try
                    {
                        long stride = Marshal.UnsafeAddrOfPinnedArrayElement(probe, 1).ToInt64() - Marshal.UnsafeAddrOfPinnedArrayElement(probe, 0).ToInt64();
                        Supported = stride == Size && Size > 0 && FieldBytes(type) == Size;
                    }
                    finally
                    {
                        handle.Free();
                    }
                }
                catch
                {
                    Supported = false;
                }
            }

            //The bytes of a value's fields alone, without padding: -1 for anything but plain numbers and structs of them
            private static long FieldBytes(Type type)
            {
                if (type.IsPrimitive)
                    return type == typeof(bool) || type == typeof(char) || type == typeof(IntPtr) || type == typeof(UIntPtr) ? -1 : Marshal.SizeOf(type);
                if (!type.IsValueType || type.IsEnum)
                    return -1;
                long total = 0;
                foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    long bytes = FieldBytes(field.FieldType);
                    if (bytes < 0)
                        return -1;
                    total += bytes;
                }
                return total;
            }
        }
        public static T[] ConsumeArray<T>(byte[] bytes, int count)
        {
            T[] toReturn = new T[count];
            for (int i = 0; i < count; i++) toReturn[i] = Consume<T>(bytes);
            return toReturn;
        }

        /// <summary>
        /// Align the stream
        /// </summary>
        public static void Align(BinaryReader reader, int val = 4)
        {
            reader.BaseStream.Seek((val - (reader.BaseStream.Position % val)) % val, SeekOrigin.Current);
        }
        public static void Align(BinaryWriter writer, int val = 4, byte fillWith = 0x00)
        {
            while (writer.BaseStream.Position % val != 0) writer.Write(fillWith);
        }

        /// <summary>
        /// Reads a string with alternating nulls up to a trailing 0x00 byte
        /// </summary>
        public static string ReadStringAlternating(byte[] bytes)
        {
            byte[] trimmed = new byte[bytes.Length / 2];
            int x = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                if (i % 2 != 0) continue;
                trimmed[x] = bytes[i];
                if (bytes[i] == 0x00) break;
                x++;
            }
            return ReadString(trimmed);
        }

        /// <summary>
        /// Reads a string up to a trailing 0x00 byte
        /// </summary>
        public static string ReadString(BinaryReader reader, int position, bool resetPosition = true)
        {
            long startPos = reader.BaseStream.Position;
            reader.BaseStream.Position = position;
            List<byte> bytes = new List<byte>();
            while (true)
            {
                byte b = reader.ReadByte();
                if (b == 0x00)
                    break;
                bytes.Add(b);
            }
            if (resetPosition) reader.BaseStream.Position = startPos;
            return Encoding.ASCII.GetString(bytes.ToArray());
        }
        public static string ReadString(byte[] byteArray, int position)
        {
            List<byte> bytes = new List<byte>();
            for (int i = 0; i < byteArray.Length; i++)
            {
                if (byteArray[position + i] == 0x00)
                    break;
                bytes.Add(byteArray[position + i]);
            }
            return Encoding.ASCII.GetString(bytes.ToArray());
        }
        public static string ReadString(BinaryReader reader)
        {
            List<byte> bytes = new List<byte>();
            while (true)
            {
                byte b = reader.ReadByte();
                if (b == 0x00)
                    break;
                bytes.Add(b);
            }
            return Encoding.ASCII.GetString(bytes.ToArray());
        }
        public static string ReadString(byte[] byteArray)
        {
            List<byte> bytes = new List<byte>();
            for (int i = 0; i < byteArray.Length; i++)
            {
                if (byteArray[i] == 0x00)
                    break;
                bytes.Add(byteArray[i]);
            }
            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        /// <summary>
        /// Writes a string without a leading length value
        /// </summary>
        public static void WriteString(string string_to_write, BinaryWriter writer, bool trailingByte = false)
        {
            byte[] content = Encoding.ASCII.GetBytes(string_to_write);
            writer.Write(content);
            if (trailingByte) writer.Write((byte)0x00);
        }

        /// <summary>
        /// Reads a string up to a trailing 0x00 byte as Windows-1252, the codepage of the game's script strings
        /// (retail text has 0x92 for an apostrophe). Every byte comes back unchanged from <see cref="GetBytesWindows1252"/>,
        /// so text read this way re-saves byte for byte.
        /// </summary>
        public static string ReadStringWindows1252(BinaryReader reader)
        {
            List<byte> bytes = new List<byte>();
            while (true)
            {
                byte b = reader.ReadByte();
                if (b == 0x00)
                    break;
                bytes.Add(b);
            }
            char[] chars = new char[bytes.Count];
            for (int i = 0; i < chars.Length; i++)
                chars[i] = bytes[i] >= 0x80 && bytes[i] < 0xA0 ? _windows1252[bytes[i] - 0x80] : (char)bytes[i];
            return new string(chars);
        }
        public static string ReadStringWindows1252(BinaryReader reader, int position, bool resetPosition = true)
        {
            long startPos = reader.BaseStream.Position;
            reader.BaseStream.Position = position;
            string str = ReadStringWindows1252(reader);
            if (resetPosition) reader.BaseStream.Position = startPos;
            return str;
        }

        /// <summary>
        /// Encodes a string as Windows-1252, without a trailing 0x00. C1 control characters keep their own byte value,
        /// and a character the codepage cannot hold becomes '?' (<see cref="GetNonWindows1252Characters"/> lists them).
        /// A null string is written as an empty one.
        /// </summary>
        public static byte[] GetBytesWindows1252(string str)
        {
            if (str == null)
                return new byte[0];

            //One byte per character, except a surrogate pair, which becomes a single '?'
            byte[] bytes = new byte[str.Length];
            int count = 0;
            for (int i = 0; i < str.Length; i++)
            {
                char c = str[i];
                if (c < 0x100)
                {
                    bytes[count++] = (byte)c;
                    continue;
                }
                int index = Array.IndexOf(_windows1252, c);
                if (index != -1)
                {
                    bytes[count++] = (byte)(0x80 + index);
                    continue;
                }
                if (char.IsHighSurrogate(c) && i + 1 < str.Length && char.IsLowSurrogate(str[i + 1])) i++;
                bytes[count++] = (byte)'?';
            }
            if (count != bytes.Length)
                Array.Resize(ref bytes, count);
            return bytes;
        }

        /// <summary>
        /// The characters of a string that Windows-1252 cannot hold, each listed once (empty if it all fits). These are the
        /// ones <see cref="GetBytesWindows1252"/> saves as '?'. A surrogate pair (an emoji, say) is listed as one character.
        /// </summary>
        public static List<string> GetNonWindows1252Characters(string str)
        {
            List<string> found = new List<string>();
            if (str == null)
                return found;

            for (int i = 0; i < str.Length; i++)
            {
                char c = str[i];
                if (c < 0x100 || Array.IndexOf(_windows1252, c) != -1)
                    continue;
                string character = c.ToString();
                if (char.IsHighSurrogate(c) && i + 1 < str.Length && char.IsLowSurrogate(str[i + 1]))
                {
                    character = str.Substring(i, 2);
                    i++;
                }
                if (!found.Contains(character))
                    found.Add(character);
            }
            return found;
        }

        //Windows-1252 0x80-0x9F (the rest of it matches Latin-1). Its five unassigned bytes map to the C1 control of the same value.
        //Written out rather than using Encoding.GetEncoding(1252), which needs a codepage provider registered on .NET Core.
        private static readonly char[] _windows1252 = new char[]
        {
            '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021', '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u017D', '\u008F',
            '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014', '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u017E', '\u0178',
        };

        /// <summary>
        /// Removes the leading nulls from a byte array, useful for cleaning byte-aligned file extracts
        /// </summary>
        public static byte[] RemoveLeadingNulls(byte[] extracted_file)
        {
            //Remove from leading
            int start_offset = 0;
            for (int i = 0; i < 4; i++)
            {
                if (extracted_file[i] == 0x00)
                {
                    start_offset = i + 1;
                    continue;
                }
                break;
            }
            byte[] to_return = new byte[extracted_file.Length - start_offset];
            Array.Copy(extracted_file, start_offset, to_return, 0, to_return.Length);
            return to_return;
        }

        /// <summary>
        /// Write a templated type
        /// </summary>
        public static void Write<T>(BinaryWriter stream, T aux)
        {
            /* ShortGuids and EntityHandles are most of what comes through here - COMMANDS.BIN alone is millions of ShortGuids -
             * and an unmanaged block per value goes through the process heap's lock while the save writes on several threads
             * at once (2.2 s of AllocHGlobal in a HAB_Airport save, ~0.9 s of it on COMMANDS.BIN's critical path). Both marshal
             * as their uints in memory order (ShortGuid is one, EntityHandle two ShortGuids, sequential and packed), so those
             * bytes are written as they are, through the same Write(byte[]). Anything else, and an EntityHandle subclass, is
             * marshalled as before. */
            if (BitConverter.IsLittleEndian)
            {
                if (typeof(T) == typeof(ShortGuid))
                {
                    stream.Write(BitConverter.GetBytes(((ShortGuid)(object)aux).AsUInt32));
                    return;
                }
                if (typeof(T) == typeof(EntityHandle) && aux != null && aux.GetType() == typeof(EntityHandle))
                {
                    EntityHandle handle = (EntityHandle)(object)aux;
                    uint entity = handle.entity_id.AsUInt32, instance = handle.composite_instance_id.AsUInt32;
                    stream.Write(new byte[] {
                        (byte)entity, (byte)(entity >> 8), (byte)(entity >> 16), (byte)(entity >> 24),
                        (byte)instance, (byte)(instance >> 8), (byte)(instance >> 16), (byte)(instance >> 24) });
                    return;
                }
            }

            int length = Marshal.SizeOf(aux);
            IntPtr ptr = Marshal.AllocHGlobal(length);
            byte[] myBuffer = new byte[length];

            Marshal.StructureToPtr(aux, ptr, true);
            Marshal.Copy(ptr, myBuffer, 0, length);
            Marshal.FreeHGlobal(ptr);

            stream.Write(myBuffer);
        }
        public static void Write<T>(BinaryWriter stream, T[] aux)
        {
            //In one go where the marshaller would only copy the bytes anyway (see BlockCopy)
            if (aux.Length > 0 && BlockCopy<T>.Supported && (long)BlockCopy<T>.Size * aux.Length <= int.MaxValue)
            {
                byte[] bytes = new byte[BlockCopy<T>.Size * aux.Length];
                GCHandle handle = GCHandle.Alloc(aux, GCHandleType.Pinned);
                try { Marshal.Copy(handle.AddrOfPinnedObject(), bytes, 0, bytes.Length); }
                finally { handle.Free(); }
                stream.Write(bytes);
                return;
            }
            //Marshalled still, but into one buffer, pinned once - not an unmanaged block, a buffer and a copy for each element.
            //Only when every element is exactly a T (each is otherwise sized as whatever it is), and nothing is written unless
            //all of them marshal: one the marshaller refuses goes element by element as before, writing what it always wrote
            //ahead of the same exception
            if (aux.Length > 0 && AllExactly(aux))
            {
                byte[] bytes = null;
                try
                {
                    int size = Marshal.SizeOf(typeof(T));
                    if ((long)size * aux.Length <= int.MaxValue)
                    {
                        byte[] buffer = new byte[size * aux.Length];
                        GCHandle handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                        try
                        {
                            IntPtr start = handle.AddrOfPinnedObject();
                            for (int i = 0; i < aux.Length; i++)
                                Marshal.StructureToPtr(aux[i], start + i * size, true);
                        }
                        finally
                        {
                            handle.Free();
                        }
                        bytes = buffer;
                    }
                }
                catch
                {
                    bytes = null;
                }
                if (bytes != null)
                {
                    stream.Write(bytes);
                    return;
                }
            }
            for (int i = 0; i < aux.Length; i++) Write<T>(stream, aux[i]);
        }
        private static bool AllExactly<T>(T[] items)
        {
            if (typeof(T).IsValueType)
                return true;
            for (int i = 0; i < items.Length; i++)
                if (items[i] == null || items[i].GetType() != typeof(T))
                    return false;
            return true;
        }
        public static void Write<T>(BinaryWriter stream, List<T> aux)
        {
            Write<T>(stream, aux.ToArray<T>());
        }

        /// <summary>
        /// Generate a hashed string for use in the animation system (FNV hash)
        /// </summary>
        public static uint AnimationHashedString(string str)
        {
            uint hash = 0x811c9dc5;
            uint prime = 0x1000193;

            for (int i = 0; i < str.Length; ++i)
            {
                char value = str[i];
                hash = hash ^ value;
                hash *= prime;
            }

            return hash;
        }

        /// <summary>
        /// Generate a hashed string for use in sound system (wwise FNV-1)
        /// </summary>
        public static uint SoundHashedString(string str)
        {
            byte[] namebytes = Encoding.UTF8.GetBytes(str.ToLower());
            uint hash = 2166136261;
            for (int i = 0; i < namebytes.Length; i++)
            {
                byte namebyte = namebytes[i];
                hash = hash * 16777619;
                hash = hash ^ namebyte;
                hash = hash & 0xFFFFFFFF;
            }
            return hash;
        }

        /// <summary>
        /// Compress a PAK file using FZIP
        /// </summary>
        public static void FZipCompressPAK(string filepath, bool appendExtension = false)
        {
            int origUnpackedSize;
            List<byte[]> uncompressedContent = new List<byte[]>();
            {
                using (BinaryReader reader = new BinaryReader(File.OpenRead(filepath)))
                {
                    origUnpackedSize = (int)reader.BaseStream.Length;

                    reader.BaseStream.Position += 16;
                    int MaxEntryCount = BinaryPrimitives.ReverseEndianness(reader.ReadInt32());
                    reader.BaseStream.Position += 12;

                    List<Tuple<int, int>> offsetAndLengths = new List<Tuple<int, int>>();
                    for (int i = 0; i < MaxEntryCount; i++)
                    {
                        reader.BaseStream.Position += 12;
                        int length = BinaryPrimitives.ReverseEndianness(reader.ReadInt32());
                        int offset = BinaryPrimitives.ReverseEndianness(reader.ReadInt32());
                        reader.BaseStream.Position += 28;

                        if (length > 0)
                            offsetAndLengths.Add(new Tuple<int, int>(offset, length));
                    }

                    long origHeaderSize = reader.BaseStream.Position;
                    reader.BaseStream.Position = 0;
                    uncompressedContent.Insert(0, reader.ReadBytes((int)origHeaderSize));

                    int endOfHeaders = 32 + (MaxEntryCount * 48);

                    foreach (Tuple<int, int> offsetAndLength in offsetAndLengths)
                    {
                        reader.BaseStream.Position = offsetAndLength.Item1 + endOfHeaders;
                        uncompressedContent.Add(reader.ReadBytes(offsetAndLength.Item2));
                    }
                }
            }

            using (BinaryWriter writer = new BinaryWriter(File.OpenWrite(filepath + (appendExtension ? ".fzip" : ""))))
            {
                writer.BaseStream.SetLength(0);

                writer.Write(new char[] { 'F', 'Z', 'I', 'P' });
                writer.Write((Int16)2);
                writer.Write((Int16)0);
                writer.Write(uncompressedContent.Count);
                writer.Write(origUnpackedSize);

                int newPakHeaderSize = 16 + (20 * uncompressedContent.Count);
                int offsetTrackerCompressed = newPakHeaderSize;
                int offsetTrackerOriginal = 0;

                List<byte[]> compressedContent = new List<byte[]>();
                for (int i = 0; i < uncompressedContent.Count; i++)
                {
                    int uncompressedSize = uncompressedContent[i].Length;
                    if (uncompressedSize < 0) uncompressedSize = 0;
                    int compressedSize = 0;

                    if (uncompressedSize != 0)
                    {
                        using (var output = new MemoryStream())
                        {
                            var settings = new LZ4EncoderSettings
                            {
                                BlockSize = uncompressedSize <= 64 * 1024 ? Mem.K64 : uncompressedSize <= 256 * 1024 ? Mem.K256 : uncompressedSize <= 1024 * 1024 ? Mem.M1 : Mem.M4,
                                ContentChecksum = true,
                                BlockChecksum = false,
                                ChainBlocks = true,
                                CompressionLevel = LZ4Level.L12_MAX
                            };

                            using (var lz4 = LZ4Stream.Encode(output, settings, leaveOpen: true))
                            {
                                lz4.Write(uncompressedContent[i], 0, uncompressedContent[i].Length);
                            }

                            byte[] bytes = output.ToArray();
                            compressedSize = bytes.Length;
                            compressedContent.Add(bytes);
                        }
                    }
                    else
                    {
                        compressedContent.Add(new byte[] { });
                    }

                    writer.Write(offsetTrackerCompressed);
                    writer.Write(compressedSize);
                    writer.Write(offsetTrackerOriginal);
                    writer.Write(uncompressedSize);
                    writer.Write((Int16)4);
                    writer.Write((Int16)0);

                    offsetTrackerCompressed += compressedSize;
                    offsetTrackerOriginal += uncompressedSize;
                }
                for (int i = 0; i < uncompressedContent.Count; i++)
                {
                    writer.Write(compressedContent[i]);
                }
            }
        }

        /// <summary>
        /// Decompress a FZIP PAK
        /// </summary>
        public static MemoryStream FZipDecompressPAK(string filepath)
        {
            MemoryStream outStream = new MemoryStream();
            using (BinaryWriter outWriter = new BinaryWriter(outStream, Encoding.UTF8, leaveOpen: true))
            {
                using (Stream stream = File.OpenRead(filepath))
                using (BinaryReader reader = new BinaryReader(stream))
                {
                    reader.BaseStream.Position += 8;
                    int count = reader.ReadInt32();
                    reader.BaseStream.Position += 4;

                    Dictionary<int, Tuple<int, int>> offsetLengthPairs = new Dictionary<int, Tuple<int, int>>();
                    for (int i = 0; i < count; i++)
                    {
                        int offset = reader.ReadInt32();
                        int compressedLength = reader.ReadInt32();
                        reader.BaseStream.Position += 4;
                        int uncompressedLength = reader.ReadInt32();
                        offsetLengthPairs.Add(offset, new Tuple<int, int>(compressedLength, uncompressedLength));
                        reader.BaseStream.Position += 4;
                    }

                    foreach (KeyValuePair<int, Tuple<int, int>> pair in offsetLengthPairs.OrderBy(p => p.Key))
                    {
                        int compressedLength = pair.Value.Item1;
                        int uncompressedLength = pair.Value.Item2;
                        reader.BaseStream.Position = pair.Key;

                        if (uncompressedLength == 0)
                            continue;

                        using (MemoryStream compressedStream = new MemoryStream(reader.ReadBytes(compressedLength)))
                        using (Stream lz4 = LZ4Stream.Decode(compressedStream))
                        {
                            byte[] content = new byte[uncompressedLength];
                            int totalRead = 0;
                            while (totalRead < content.Length)
                            {
                                int read = lz4.Read(content, totalRead, content.Length - totalRead);
                                totalRead += read;
                            }
                            outWriter.Write(content);
                        }
                    }
                }

                outStream.Position = 0;
                return outStream;
            }
        }

        /// <summary>
        /// GZIP compress
        /// </summary>
        public static void GZIPCompress(string filepath, bool appendExtension = false)
        {
            byte[] content = File.ReadAllBytes(filepath);
            using (FileStream fs = File.Create(filepath))
            {
                using (GZipStream stream = new GZipStream(fs, CompressionLevel.Optimal))
                {
                    stream.Write(content, 0, content.Length);
                    stream.Flush();
                }
            }
        }

        /// <summary>
        /// GZIP decompress 
        /// </summary>
        public static GZipStream GZIPDecompress(Stream stream)
        {
            return new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
        }

        /// <summary>
        /// Clear radiosity data from the level's directory - this directly modifies the files on disk, not the files in the Level object.
        /// </summary>
        public static void ClearRadiosityOnDisk(Level level)
        {
            ClearRadiosityAt(level.Filepath);
            if (level.Patched)
                ClearRadiosityPatchOnDisk(level);
        }

        /// <summary>
        /// Clear radiosity data from the level's patch directory - this directly modifies the files on disk, not the files in the Level object.
        /// </summary>
        public static void ClearRadiosityPatchOnDisk(Level level)
        {
            ClearRadiosityAt(level.Filepath.TrimEnd('/').TrimEnd('\\') + "_PATCH");
        }

        private static void ClearRadiosityAt(string root)
        {
            string world = root + "/WORLD/";
            if (Directory.Exists(world))
                File.WriteAllBytes(world + "RADIOSITY_COLLISION_MAPPING.BIN", new byte[4]);

            string renderable = root + "/RENDERABLE/";
            if (Directory.Exists(renderable))
            {
                string compressed = renderable + "RADIOSITY_RUNTIME.BIN.GZ";
                if (File.Exists(compressed))
                {
                    File.WriteAllBytes(compressed, new byte[0]);
                    GZIPCompress(compressed);
                }
                else
                {
                    File.WriteAllBytes(renderable + "RADIOSITY_RUNTIME.BIN", new byte[0]);
                }
                File.Delete(renderable + "RADIOSITY_INSTANCE_MAP.TXT");
                File.Delete(RadiosityRuntime.GetOwnershipMarkerPath(renderable + "RADIOSITY_RUNTIME.BIN"));
                File.Delete(RadiosityRuntime.GetOwnershipMarkerPath(renderable + "RADIOSITY_RUNTIME.BIN.GZ"));
                File.Delete(RadiosityRuntime.GetPendingDeltaPath(renderable + "RADIOSITY_RUNTIME.BIN"));
                File.Delete(RadiosityRuntime.GetPendingDeltaPath(renderable + "RADIOSITY_RUNTIME.BIN.GZ"));
            }
        }

        /// <summary>
        /// Checks a given filepath to see if it's a valid path to the Alien: Isolation root folder
        /// </summary>
        public static bool IsGameDirectoryValid(string directory)
        {
            //NOTE: No longer checking for AI.exe to support non-Windows versions of the game.

            if (string.IsNullOrWhiteSpace(directory))
                return false;

            if (!Directory.Exists(directory + "/data"))
                return false;
            if (!Directory.Exists(directory + "/data/env"))
                return false;
            if (!File.Exists(directory + "/data/tasks.txt"))
                return false;
            if (!File.Exists(directory + "/data/gbl_item.bml"))
                return false;
            if (!File.Exists(directory + "/data/packages/main.pkg"))
                return false;
            if (!File.Exists(directory + "/data/env/global/world/global_textures.all.pak"))
                return false;

            return true;
        }

        /// <summary>
        /// Convert a model component to a renderable element using its default materials
        /// </summary>
        public static List<RenderableElements.Element> ToRenderableElements(this Models.CS2.Component model)
        {
            List<RenderableElements.Element> reds = new List<RenderableElements.Element>();
            List<RenderableElements.Element> lod = new List<RenderableElements.Element>();
            for (int i = model.LODs.Count - 1; i >= 0; --i)
            {
                for (int x = 0; x < model.LODs[i].Submeshes.Count; x++)
                {
                    RenderableElements.Element element = new RenderableElements.Element()
                    {
                        Model = model.LODs[i].Submeshes[x],
                        Material = model.LODs[i].Submeshes[x].Material,
                    };
                    if (x == 0)
                    {
                        element.LODs.AddRange(lod);
                        lod.Clear();
                    }
                    if (i != 0)
                    {
                        lod.Add(element);
                    }
                    else
                    {
                        reds.Add(element);
                    }
                }
            }
            return reds;
        }

        /// <summary>
        /// Load a Level by passing AI.exe's folder, and the name of the level in ENV (e.g. Production/Frontend)
        /// </summary>
        public static Level LoadLevel(string pathToAI, string level)
        {
            return new Level(pathToAI + "\\DATA\\ENV\\" + level, new Global(pathToAI + "\\DATA\\ENV\\GLOBAL\\"));
        }

        /// <summary>
        /// Given a set of renderable elements, figure out the renderable instance's type - this metadata can be used to decipher things such as MVR constants.
        /// </summary>
        public static RenderableInstanceType CalculateRenderableType(this List<Element> elements)
        {
            if ((elements[0].Material.Shader.UbershaderRequirementFlags & (1L << (int)SHADER_REQUIREMENTS.DEFERRED_LIGHTING)) != 0)
            {
                return RenderableInstanceType.LIGHT; 
            }
            else if ((elements[0].Material.Shader.UbershaderRequirementFlags & (1L << (int)SHADER_REQUIREMENTS.PARTICLE)) != 0 ||
                     (elements[0].Material.Shader.UbershaderRequirementFlags & (1L << (int)SHADER_REQUIREMENTS.RIBBON)) != 0)
            {
                if (elements[0].Material.OfflineLightFeatures == 1)
                {
                    return RenderableInstanceType.DYNAMICFX_UNIQUE_MAT;
                }
                else
                {
                    return RenderableInstanceType.DYNAMICFX;
                }
            }
            else if ((elements[0].Material.Shader.UbershaderRequirementFlags & (1L << (int)SHADER_REQUIREMENTS.CHARACTER)) != 0)
            {
                return RenderableInstanceType.CHARACTER;
            }
            else if (elements[0].Material.Shader.Ubershader == SHADER_LIST.CA_ENVIRONMENT)
            {
                if ((elements[0].Material.Shader.UbershaderRequirementFlags & (1L << (int)SHADER_REQUIREMENTS.APPROXIMATE_LIGHTING)) != 0 ||
                    (elements[0].Material.Shader.UbershaderRequirementFlags & (1L << (int)SHADER_REQUIREMENTS.DECAL)) != 0)
                {
                    return RenderableInstanceType.ENVIRONMENT_EXTRA;
                }

                foreach (Element e in elements)
                {
                    if (e?.Material?.Shader?.Ubershader == SHADER_LIST.CA_ENVIRONMENT &&
                        (e?.Material?.Shader?.UbershaderFeatureFlags & (1L << (int)CA_ENVIRONMENT.FEATURES.EMISSIVE)) != 0)
                    {
                        return RenderableInstanceType.ENVIRONMENT_EXTRA;
                    }
                }

                return RenderableInstanceType.ENVIRONMENT;
            }
            else if (elements[0].Material.Shader.Ubershader == SHADER_LIST.CA_PLANET)
            {
                return RenderableInstanceType.PLANET; 
            }
            else if (elements[0].Material.Shader.Ubershader == SHADER_LIST.CA_FOGSPHERE)
            {
                return RenderableInstanceType.FOGSPHERE;
            }
            else
            {
                return RenderableInstanceType.MISC;
            }
        }

#if GODOT
        /// <summary>
        /// Loads a lookup table: the copy compiled into the build, else one in streaming_assets/ (or data/) beside the exported exe,
        /// .NET output folder, or Godot project root.
        /// </summary>
        internal static byte[] ReadStreamingAsset(string fileName)
        {
            //The copy compiled into this build is the current one: a file of the same name on disk (an older export's
            //streaming_assets, say, which once shipped a July info.dat that won over the embedded one) is only looked for
            //when the build has none
            if (TryReadEmbeddedStreamingAsset(fileName, out byte[] embedded))
                return embedded;

            List<string> searchedPaths = new List<string>();
            foreach (string directory in GetStreamingAssetSearchDirectories())
            {
                string path = Path.Combine(directory, fileName);
                searchedPaths.Add(path);
                if (File.Exists(path))
                    return File.ReadAllBytes(path);
            }

            throw new FileNotFoundException(
                $"Streaming asset '{fileName}' was not found on disk or as an embedded resource. Checked:\n{string.Join(System.Environment.NewLine, searchedPaths)}");
        }

        internal static bool TryReadEmbeddedStreamingAsset(string fileName, out byte[] content)
        {
            content = null;
            try
            {
                switch (fileName)
                {
                    case "info.dat":
                        content = Properties.Resources.info;
                        break;
                }
            }
            catch
            {
                content = null;
            }
            if (content != null && content.Length > 0)
                return true;

            /* Not under the name the Resources class asks for: a host project that compiles these sources embeds the resx
               under its own namespace unless told otherwise (the viewer once did, so this copy was never found and the
               build only worked while a loose copy sat beside the exe). Found by the end of its name instead. */
            if (fileName == "info.dat")
            {
                string[] resources;
                try { resources = typeof(Utilities).Assembly.GetManifestResourceNames(); }
                catch { resources = new string[0]; }
                foreach (string resource in resources)
                {
                    if (!resource.EndsWith("Properties.Resources.resources", StringComparison.Ordinal))
                        continue;
                    try
                    {
                        System.Resources.ResourceManager manager = new System.Resources.ResourceManager(resource.Substring(0, resource.Length - ".resources".Length), typeof(Utilities).Assembly);
                        content = manager.GetObject("info") as byte[];
                        if (content != null && content.Length > 0)
                            return true;
                    }
                    catch
                    {
                    }
                }
            }
            content = null;
            return false;
        }

        private static IEnumerable<string> GetStreamingAssetSearchDirectories()
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string root in GetStreamingAssetSearchRoots())
            {
                foreach (string directory in ExpandStreamingAssetFolders(root))
                {
                    if (seen.Add(directory))
                        yield return directory;
                }
            }
        }

        private static IEnumerable<string> ExpandStreamingAssetFolders(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
                yield break;

            yield return Path.Combine(root, "streaming_assets");
            yield return Path.Combine(root, "data");

            if (!Directory.Exists(root))
                yield break;

            string[] dataDirectories;
            try
            {
                dataDirectories = Directory.GetDirectories(root, "data_*");
            }
            catch
            {
                yield break;
            }

            for (int i = 0; i < dataDirectories.Length; i++)
            {
                yield return Path.Combine(dataDirectories[i], "streaming_assets");
                yield return Path.Combine(dataDirectories[i], "data");
            }
        }

        private static List<string> GetStreamingAssetSearchRoots()
        {
            List<string> roots = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddRoot(string path)
            {
                if (string.IsNullOrWhiteSpace(path))
                    return;

                try
                {
                    path = Path.GetFullPath(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                }
                catch
                {
                    return;
                }

                if (seen.Add(path))
                    roots.Add(path);
            }

            AddGodotRuntimeSearchRoots(AddRoot);

            AddRoot(Directory.GetCurrentDirectory());

            string godotProject = System.Environment.GetEnvironmentVariable("GODOT_PROJECT_PATH");
            if (!string.IsNullOrWhiteSpace(godotProject))
                AddRoot(godotProject);

            string cwd = Directory.GetCurrentDirectory();
            AddRoot(Path.GetFullPath(Path.Combine(cwd, "Source", "CathodeLib", "CathodeLib", "Resources")));
            AddRoot(Path.GetFullPath(Path.Combine(cwd, "..", "..", "..", "CathodeLib", "CathodeLib", "Resources")));
            AddRoot(Path.GetFullPath(Path.Combine(cwd, "streaming_assets")));
            AddRoot(Path.GetFullPath(Path.Combine(cwd, "Source", "Dependencies", "LevelViewer", "CathodeEditorGodot", "streaming_assets")));

            return roots;
        }

        private static void AddGodotRuntimeSearchRoots(Action<string> addRoot)
        {
            try
            {
                if (Engine.IsEditorHint())
                {
                    string projectDirectory = ProjectSettings.GlobalizePath("res://");
                    if (!string.IsNullOrWhiteSpace(projectDirectory))
                        addRoot(projectDirectory);
                    return;
                }

                // Exported .NET builds load CathodeLib from data_<project>_<platform>/ next to the exe.
                string assemblyPath = typeof(Utilities).Assembly.Location;
                if (!string.IsNullOrWhiteSpace(assemblyPath))
                    addRoot(Path.GetDirectoryName(assemblyPath));

                addRoot(AppContext.BaseDirectory);

                string executablePath = OS.GetExecutablePath();
                if (!string.IsNullOrWhiteSpace(executablePath))
                {
                    string executableDirectory = Path.GetDirectoryName(executablePath);
                    addRoot(executableDirectory);
                    AddGodotDataSubdirectoryRoots(executableDirectory, addRoot);
                }

                string baseDirectory = AppContext.BaseDirectory;
                if (!string.IsNullOrWhiteSpace(baseDirectory))
                {
                    string parentDirectory = Path.GetDirectoryName(baseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (!string.IsNullOrWhiteSpace(parentDirectory))
                    {
                        addRoot(parentDirectory);
                        AddGodotDataSubdirectoryRoots(parentDirectory, addRoot);
                    }
                }
            }
            catch
            {
                // Godot API not available yet; other search roots still apply.
            }
        }

        private static void AddGodotDataSubdirectoryRoots(string root, Action<string> addRoot)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return;

            try
            {
                foreach (string dataDirectory in Directory.GetDirectories(root, "data_*"))
                    addRoot(dataDirectory);
            }
            catch
            {
            }
        }
#endif
    }

    public static class Paths
    {
        public static string CustomInfoDat = "data/info.dat"; //Set this path to a local CustomTable to override the one embedded in CathodeLib
    }

    public static class MathsUtils
    {
        public static (decimal, decimal, decimal) ToYawPitchRoll(this Quaternion q)
        {
            decimal SafeConvertToDecimal(double value)
            {
                if (double.IsNaN(value) || double.IsInfinity(value))
                    return 0m;

                const double maxDecimal = (double)decimal.MaxValue;
                const double minDecimal = (double)decimal.MinValue;

                if (value > maxDecimal) value = maxDecimal;
                if (value < minDecimal) value = minDecimal;

                try
                {
                    return Convert.ToDecimal(value);
                }
                catch (OverflowException)
                {
                    return 0m;
                }
            }

            if (float.IsNaN(q.X) || float.IsNaN(q.Y) || float.IsNaN(q.Z) || float.IsNaN(q.W) ||
                float.IsInfinity(q.X) || float.IsInfinity(q.Y) || float.IsInfinity(q.Z) || float.IsInfinity(q.W))
            {
                return (0m, 0m, 0m);
            }

            double yawRad = Math.Atan2(2 * (q.Y * q.W + q.X * q.Z), 1 - 2 * (q.Y * q.Y + q.X * q.X));
            double pitchRad = Math.Asin(Math.Max(-1, Math.Min(1, 2 * (q.X * q.W - q.Z * q.Y)))); // Clamp to [-1, 1] to prevent domain error
            double rollRad = Math.Atan2(2 * (q.Z * q.W + q.X * q.Y), 1 - 2 * (q.X * q.X + q.Z * q.Z));

            decimal yaw = SafeConvertToDecimal(yawRad * (180 / Math.PI));
            decimal pitch = SafeConvertToDecimal(pitchRad * (180 / Math.PI));
            decimal roll = SafeConvertToDecimal(rollRad * (180 / Math.PI));

            return (yaw, pitch, roll);
        }

        public static Vector3 AddEulerAngles(this Vector3 euler1, Vector3 euler2)
        {
            Vector3 result = euler1 + euler2;
            result = NormalizeEulerAngles(result);
            return result;
        }
        private static Vector3 NormalizeEulerAngles(Vector3 angles)
        {
            angles.X = NormalizeAngle(angles.X);
            angles.Y = NormalizeAngle(angles.Y);
            angles.Z = NormalizeAngle(angles.Z);
            return angles;
        }
        private static float NormalizeAngle(float angle)
        {
            angle = angle % 360;
            if (angle > 180)
            {
                angle -= 360;
            }
            if (angle < -180)
            {
                angle += 360;
            }
            return angle;
        }

        public static double Deg2Rad(double degrees)
        {
            return degrees * (Math.PI / 180.0);
        }

        public static double sRGBToLinear(float x)
        {
            const float a = 0.055f;
            if (x <= 0.04045f)
            {
                return x * (1.0f / 12.92f);
            }
            else
            {
                return Math.Pow((x + a) * (1.0f / (1.0f + a)), 2.4f);
            }
        }
    }

    public static class BigEndianUtils
    {
        public static Int64 ReadInt64(BinaryReader Reader, bool bigEndian = true)
        {
            var data = Reader.ReadBytes(8);
            if (bigEndian) Array.Reverse(data);
            return BitConverter.ToInt64(data, 0);
        }
        public static UInt64 ReadUInt64(BinaryReader Reader, bool bigEndian = true)
        {
            var data = Reader.ReadBytes(8);
            if (bigEndian) Array.Reverse(data);
            return BitConverter.ToUInt64(data, 0);
        }

        public static Int32 ReadInt32(BinaryReader Reader, bool bigEndian = true)
        {
            byte[] data = Reader.ReadBytes(4);
            if (bigEndian) Array.Reverse(data);
            return BitConverter.ToInt32(data, 0);
        }
        public static UInt32 ReadUInt32(BinaryReader Reader, bool bigEndian = true)
        {
            var data = Reader.ReadBytes(4);
            if (bigEndian) Array.Reverse(data);
            return BitConverter.ToUInt32(data, 0);
        }

        public static Int16 ReadInt16(BinaryReader Reader, bool bigEndian = true)
        {
            var data = Reader.ReadBytes(2);
            if (bigEndian) Array.Reverse(data);
            return BitConverter.ToInt16(data, 0);
        }
        public static UInt16 ReadUInt16(BinaryReader Reader, bool bigEndian = true)
        {
            var data = Reader.ReadBytes(2);
            if (bigEndian) Array.Reverse(data);
            return BitConverter.ToUInt16(data, 0);
        }

        public static byte[] FlipEndian(byte[] ThisEndian)
        {
            Array.Reverse(ThisEndian);
            return ThisEndian;
        }
        public static byte[] FlipEndian(Int64 ThisEndian)
        {
            return FlipEndian(BitConverter.GetBytes(ThisEndian));
        }
        public static byte[] FlipEndian(UInt64 ThisEndian)
        {
            return FlipEndian(BitConverter.GetBytes(ThisEndian));
        }
        public static byte[] FlipEndian(Int32 ThisEndian)
        {
            return FlipEndian(BitConverter.GetBytes(ThisEndian));
        }
        public static byte[] FlipEndian(UInt32 ThisEndian)
        {
            return FlipEndian(BitConverter.GetBytes(ThisEndian));
        }
        public static byte[] FlipEndian(Int16 ThisEndian)
        {
            return FlipEndian(BitConverter.GetBytes(ThisEndian));
        }
        public static byte[] FlipEndian(UInt16 ThisEndian)
        {
            return FlipEndian(BitConverter.GetBytes(ThisEndian));
        }
    }

    public enum PakLocation
    {
        LEVEL,
        GLOBAL
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct OffsetPair
    {
        public int GlobalOffset;
        public int EntryCount;

        public OffsetPair(int _go, int _ec)
        {
            GlobalOffset = _go;
            EntryCount = _ec;
        }
        public OffsetPair(long _go, int _ec)
        {
            GlobalOffset = (int)_go;
            EntryCount = _ec;
        }
    }

    /// <summary>
    /// This acts as a helper class for the link between legacy data and Commands. MVR, resources, and character assets use this link.
    /// It defines the ID of the entity we're interested in and the instance ID of the composite that contains it.
    /// The instance ID identifies the hierarchy the composite was created at. This can be generated with GenerateInstance.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public class EntityHandle
    {
        public ShortGuid entity_id = ShortGuid.Invalid;             //The ID of the entity within its written composite
        public ShortGuid composite_instance_id = ShortGuid.Invalid; //The instance of the composite this entity is in when created via hierarchy

        public EntityHandle() { }
        public EntityHandle(EntityPath hierarchy)
        {
            entity_id = hierarchy.GetPointedEntityID();
            composite_instance_id = hierarchy.GenerateCompositeInstanceID();
        }

        public override bool Equals(object obj)
        {
            if (!(obj is EntityHandle)) return false;
            return (EntityHandle)obj == this;
        }

        public static bool operator ==(EntityHandle x, EntityHandle y)
        {
            if (ReferenceEquals(x, null)) return ReferenceEquals(y, null);
            if (ReferenceEquals(y, null)) return ReferenceEquals(x, null);
            if (x.entity_id != y.entity_id) return false;
            if (x.composite_instance_id != y.composite_instance_id) return false;
            return true;
        }
        public static bool operator !=(EntityHandle x, EntityHandle y)
        {
            return !(x == y);
        }

        public override int GetHashCode()
        {
            int hashCode = -539839184;
            hashCode = hashCode * -1521134295 + entity_id.GetHashCode();
            hashCode = hashCode * -1521134295 + composite_instance_id.GetHashCode();
            return hashCode;
        }
    }

    /*
    [Serializable]
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct Vector3 : ICloneable
    {
        public Vector3(float _x, float _y, float _z)
        {
            vals = new float[3] { 0, 0, 0 };
            x = _x;
            y = _y;
            z = _z;
        }

        public override bool Equals(object obj)
        {
            if (!(obj is Vector3)) return false;
            return (Vector3)obj == this;
        }
        public static bool operator ==(Vector3 x, Vector3 y)
        {
            if (ReferenceEquals(x, null)) return ReferenceEquals(y, null);
            if (ReferenceEquals(y, null)) return ReferenceEquals(x, null);
            if (x.x != y.x) return false;
            if (x.y != y.y) return false;
            if (x.z != y.z) return false;
            return true;
        }
        public static Vector3 operator +(Vector3 x, Vector3 y)
        {
            return new Vector3(x.x + y.x, x.y + y.y, x.z + y.z);
        }
        public static bool operator !=(Vector3 x, Vector3 y)
        {
            return !(x == y);
        }
        public override int GetHashCode()
        {
            return (int)(x * y * z * 100);
        }

        public object Clone()
        {
            return new Vector3(this.x, this.y, this.z);
        }

        public override string ToString()
        {
            return "(" + x + ", " + y + ", " + z + ")";
        }

        public float x { 
            get { return (vals == null) ? 0.0f : vals[0]; } 
            set
            {
                if (vals == null) vals = new float[3] { value, 0, 0 };
                else vals[0] = value;
            }
        }
        public float y
        {
            get { return (vals == null) ? 0.0f : vals[1]; }
            set
            {
                if (vals == null) vals = new float[3] { 0, value, 0 };
                else vals[1] = value;
            }
        }
        public float z
        {
            get { return (vals == null) ? 0.0f : vals[2]; }
            set
            {
                if (vals == null) vals = new float[3] { 0, 0, value };
                else vals[2] = value;
            }
        }

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        private float[] vals;
    }
    */

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct fourcc
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
        public char[] V;

        public override string ToString()
        {
            return new string(V);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public class ColourRGBA8
    {
        public byte R;
        public byte G;
        public byte B;
        public byte A;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public class Vector2u8
    {
        public byte X;
        public byte Y;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public class Vector4u8
    {
        public byte X;
        public byte Y;
        public byte Z;
        public byte W;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public class Vector4u16
    {
        public ushort X;
        public ushort Y;
        public ushort Z;
        public ushort W;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public class Vector3u32
    {
        public uint X;
        public uint Y;
        public uint Z;
    }

    /// <summary>
    /// A ushort offset/count pair.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public class SliceU16
    {
        public ushort Offset;
        public ushort Count;
    }

    internal class StreamSlice : Stream
    {
        public Stream BaseStream;
        private long start;
        private long end;
        private bool locked;

        public StreamSlice(Stream stream, long bytesToSlice)
        {
            BaseStream = stream;
            start = stream.Position;
            end = stream.Position + bytesToSlice;
        }

        public void Lock()
        {
            locked = true;
        }

        public override bool CanRead => BaseStream.CanRead;

        public override bool CanSeek => BaseStream.CanSeek;

        public override bool CanWrite => BaseStream.CanWrite;

        public override long Length { get => end - start; }

        public override long Position { get => BaseStream.Position - start; set => throw new NotImplementedException(); }

        public override void Flush() => BaseStream.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int maxNumberOfBytesReadable = ( int ) (end - Position);
			count = Math.Min(count, maxNumberOfBytesReadable);
            return BaseStream.Read(buffer, offset, count);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!CanSeek) throw new NotSupportedException();
            long newPositionFromStart;
            switch (origin)
            {
                case SeekOrigin.Current:
                    newPositionFromStart = Position + offset;
                    break;
                case SeekOrigin.Begin:
                    newPositionFromStart = start + offset;
                    break;
                case SeekOrigin.End:
                    newPositionFromStart = end - offset;
                    break;
                default:
                    throw new IOException("Default case reached in origin switch block");
            }
            if (newPositionFromStart < start)
                throw new IOException("Cannot seek beyond the start of the stream slice.");
            return Seek(newPositionFromStart, SeekOrigin.Begin) - start;
        }

        public override void SetLength(long value) {
            if (!locked)
            {
                end = start + value;
            }
        }

		public override void Write(byte[] buffer, int offset, int count)
		{
			int maxNumberOfBytesWritable = ( int ) (end - Position);
			count = Math.Min(count, maxNumberOfBytesWritable);
			BaseStream.Write(buffer, offset, count);
		}
	}

}

namespace CathodeLib.ObjectExtensions
{
    public static class ObjectExtensions
    {
        private static readonly MethodInfo CloneMethod = typeof(Object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance);

        public static bool IsPrimitive(this Type type)
        {
            if (type == typeof(String)) return true;
            return (type.IsValueType & type.IsPrimitive);
        }

        public static Object Copy(this Object originalObject)
        {
            return InternalCopy(originalObject, new Dictionary<Object, Object>(new ReferenceEqualityComparer()));
        }
        private static Object InternalCopy(Object originalObject, IDictionary<Object, Object> visited)
        {
            if (originalObject == null) return null;
            var typeToReflect = originalObject.GetType();
            if (IsPrimitive(typeToReflect)) return originalObject;
            if (visited.TryGetValue(originalObject, out object obj)) return obj;
            if (typeof(Delegate).IsAssignableFrom(typeToReflect)) return null;
            var cloneObject = CloneMethod.Invoke(originalObject, null);
            if (typeToReflect.IsArray)
            {
                var arrayType = typeToReflect.GetElementType();
                if (IsPrimitive(arrayType) == false)
                {
                    Array clonedArray = (Array)cloneObject;
                    clonedArray.ForEach((array, indices) => array.SetValue(InternalCopy(clonedArray.GetValue(indices), visited), indices));
                }

            }
            visited.Add(originalObject, cloneObject);
            CopyFields(originalObject, visited, cloneObject, typeToReflect);
            RecursiveCopyBaseTypePrivateFields(originalObject, visited, cloneObject, typeToReflect);
            return cloneObject;
        }

        private static void RecursiveCopyBaseTypePrivateFields(object originalObject, IDictionary<object, object> visited, object cloneObject, Type typeToReflect)
        {
            if (typeToReflect.BaseType != null)
            {
                RecursiveCopyBaseTypePrivateFields(originalObject, visited, cloneObject, typeToReflect.BaseType);
                CopyFields(originalObject, visited, cloneObject, typeToReflect.BaseType, BindingFlags.Instance | BindingFlags.NonPublic, info => info.IsPrivate);
            }
        }

        private static void CopyFields(object originalObject, IDictionary<object, object> visited, object cloneObject, Type typeToReflect, BindingFlags bindingFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.FlattenHierarchy, Func<FieldInfo, bool> filter = null)
        {
            foreach (FieldInfo fieldInfo in typeToReflect.GetFields(bindingFlags))
            {
                if (filter != null && filter(fieldInfo) == false) continue;
                if (IsPrimitive(fieldInfo.FieldType)) continue;
                var originalFieldValue = fieldInfo.GetValue(originalObject);
                var clonedFieldValue = InternalCopy(originalFieldValue, visited);
                fieldInfo.SetValue(cloneObject, clonedFieldValue);
            }
        }
        public static T Copy<T>(this T original)
        {
            return (T)Copy((Object)original);
        }
    }

    public class ReferenceEqualityComparer : EqualityComparer<Object>
    {
        public override bool Equals(object x, object y)
        {
            return ReferenceEquals(x, y);
        }
        public override int GetHashCode(object obj)
        {
            if (obj == null) return 0;
            return obj.GetHashCode();
        }
    }
}

namespace CathodeLib.ArrayExtensions
{ 
    public static class ArrayExtensions
    {
        public static void ForEach(this Array array, Action<Array, int[]> action)
        {
            if (array.LongLength == 0) return;
            ArrayTraverse walker = new ArrayTraverse(array);
            do action(array, walker.Position);
            while (walker.Step());
        }
    }

    internal class ArrayTraverse
    {
        public int[] Position;
        private int[] maxLengths;

        public ArrayTraverse(Array array)
        {
            maxLengths = new int[array.Rank];
            for (int i = 0; i < array.Rank; ++i)
            {
                maxLengths[i] = array.GetLength(i) - 1;
            }
            Position = new int[array.Rank];
        }

        public bool Step()
        {
            for (int i = 0; i < Position.Length; ++i)
            {
                if (Position[i] < maxLengths[i])
                {
                    Position[i]++;
                    for (int j = 0; j < i; j++)
                    {
                        Position[j] = 0;
                    }
                    return true;
                }
            }
            return false;
        }
    }
}