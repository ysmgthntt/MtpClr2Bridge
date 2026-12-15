using System;
using System.IO;

namespace MtpClr2Bridge.XunitV1.Host;

internal static class PeArchitectureDetector
{
    public static string ResolveArchitecture(string assemblyPath, string? requestedArch)
    {
        if (requestedArch != null && requestedArch.Length > 0)
        {
            string normalized = requestedArch.Trim().ToLowerInvariant();
            if (normalized == "x86" || normalized == "x64")
            {
                return normalized;
            }
        }

        string? detected = TryDetectFromPeHeader(assemblyPath);
        if (detected != null)
        {
            return detected;
        }

        return Environment.Is64BitOperatingSystem ? "x64" : "x86";

        static string? TryDetectFromPeHeader(string path)
        {
            try
            {
                using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using BinaryReader reader = new BinaryReader(stream);

                if (stream.Length < 0x40)
                {
                    return null;
                }

                // DOS header "MZ"
                if (reader.ReadUInt16() != 0x5A4D)
                {
                    return null;
                }

                stream.Seek(0x3C, SeekOrigin.Begin);
                int peOffset = reader.ReadInt32();
                if (peOffset < 0 || peOffset + 0x18 > stream.Length)
                {
                    return null;
                }

                stream.Seek(peOffset, SeekOrigin.Begin);
                // "PE\0\0"
                if (reader.ReadUInt32() != 0x00004550)
                {
                    return null;
                }

                // COFF File Header (20 bytes)
                ushort machine = reader.ReadUInt16();
                stream.Seek(18, SeekOrigin.Current);

                // Optional Header Magic: 0x10B = PE32, 0x20B = PE32+
                ushort magic = reader.ReadUInt16();
                if (magic == 0x20B || machine == 0x8664)
                {
                    return "x64";
                }

                if (magic != 0x10B)
                {
                    return null;
                }

                // PE32: CLI Header data directory entry is at optional header offset 208 (206 bytes after magic)
                long cliDirOffset = peOffset + 4 + 20 + 208;
                if (cliDirOffset + 8 > stream.Length)
                {
                    return null;
                }

                stream.Seek(cliDirOffset, SeekOrigin.Begin);
                uint cliHeaderRva = reader.ReadUInt32();
                uint cliHeaderSize = reader.ReadUInt32();
                if (cliHeaderRva == 0 || cliHeaderSize == 0)
                {
                    return "x86";
                }

                // Read section headers to convert CLI Header RVA to file offset
                stream.Seek(peOffset + 6, SeekOrigin.Begin);
                ushort sectionCount = reader.ReadUInt16();
                stream.Seek(peOffset + 20, SeekOrigin.Begin);
                ushort optionalHeaderSize = reader.ReadUInt16();
                long sectionTableOffset = peOffset + 24 + optionalHeaderSize;

                uint? cliFileOffset = null;
                for (int i = 0; i < sectionCount; i++)
                {
                    long entryOffset = sectionTableOffset + (i * 40);
                    if (entryOffset + 40 > stream.Length)
                    {
                        break;
                    }

                    stream.Seek(entryOffset + 8, SeekOrigin.Begin);
                    uint virtualSize = reader.ReadUInt32();
                    uint virtualAddress = reader.ReadUInt32();
                    uint sizeOfRawData = reader.ReadUInt32();
                    uint pointerToRawData = reader.ReadUInt32();

                    uint span = virtualSize > 0 ? virtualSize : sizeOfRawData;
                    if (cliHeaderRva >= virtualAddress && cliHeaderRva < virtualAddress + span)
                    {
                        cliFileOffset = (cliHeaderRva - virtualAddress) + pointerToRawData;
                        break;
                    }
                }

                if (!cliFileOffset.HasValue || cliFileOffset.Value + 20 > stream.Length)
                {
                    return null;
                }

                // COR20 Header: Flags is at offset 16
                stream.Seek(cliFileOffset.Value + 16, SeekOrigin.Begin);
                uint corFlags = reader.ReadUInt32();

                const uint ComImageFlags32BitRequired = 0x00000002;
                const uint ComImageFlags32BitPreferred = 0x00020000;
                if ((corFlags & (ComImageFlags32BitRequired | ComImageFlags32BitPreferred)) != 0)
                {
                    return "x86";
                }

                // AnyCPU
                return Environment.Is64BitOperatingSystem ? "x64" : "x86";
            }
            catch
            {
                return null;
            }
        }
    }
}
