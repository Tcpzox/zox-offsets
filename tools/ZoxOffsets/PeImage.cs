namespace ZoxOffsets;

/// <summary>
/// A PE file, parsed just far enough to scan it: sections, the image base and
/// the RVA → file-offset map. No dependencies, because this runs in CI on a
/// downloaded client binary and nothing else.
/// </summary>
public sealed class PeImage
{
    public byte[] Data { get; }
    public ulong ImageBase { get; }
    public uint SizeOfImage { get; }
    public IReadOnlyList<PeSection> Sections { get; }

    private PeImage(byte[] data, ulong imageBase, uint sizeOfImage, IReadOnlyList<PeSection> sections)
    {
        Data = data;
        ImageBase = imageBase;
        SizeOfImage = sizeOfImage;
        Sections = sections;
    }

    public static PeImage Load(string path) => Parse(File.ReadAllBytes(path));

    public static PeImage Parse(byte[] data)
    {
        if (data.Length < 0x40)
            throw new InvalidDataException("file is too small to be a PE image");

        int peOffset = BitConverter.ToInt32(data, 0x3C);
        if (peOffset <= 0 || peOffset + 0x18 > data.Length)
            throw new InvalidDataException("not a PE image (no e_lfanew)");

        if (data[peOffset] != 'P' || data[peOffset + 1] != 'E' ||
            data[peOffset + 2] != 0 || data[peOffset + 3] != 0)
            throw new InvalidDataException("not a PE image (missing PE signature)");

        int coff = peOffset + 4;
        int numberOfSections = BitConverter.ToUInt16(data, coff + 2);
        int optionalHeaderSize = BitConverter.ToUInt16(data, coff + 16);
        int optional = coff + 20;

        ushort magic = BitConverter.ToUInt16(data, optional);
        if (magic != 0x20B && magic != 0x10B)
            throw new InvalidDataException($"unknown optional header magic 0x{magic:X}");

        bool pe32Plus = magic == 0x20B;
        ulong imageBase = pe32Plus
            ? BitConverter.ToUInt64(data, optional + 24)
            : BitConverter.ToUInt32(data, optional + 28);
        uint sizeOfImage = BitConverter.ToUInt32(data, optional + 56);

        var sections = new List<PeSection>(numberOfSections);
        int sectionStart = optional + optionalHeaderSize;

        for (int i = 0; i < numberOfSections; i++)
        {
            int at = sectionStart + i * 40;
            if (at + 40 > data.Length)
                break;

            string name = System.Text.Encoding.ASCII
                .GetString(data, at, 8).TrimEnd('\0');

            sections.Add(new PeSection(
                name,
                VirtualAddress: BitConverter.ToUInt32(data, at + 12),
                VirtualSize: BitConverter.ToUInt32(data, at + 8),
                RawPointer: BitConverter.ToUInt32(data, at + 20),
                RawSize: BitConverter.ToUInt32(data, at + 16),
                Characteristics: BitConverter.ToUInt32(data, at + 36)));
        }

        return new PeImage(data, imageBase, sizeOfImage, sections);
    }

    public PeSection? SectionOf(ulong rva)
    {
        foreach (var section in Sections)
        {
            if (rva >= section.VirtualAddress &&
                rva < section.VirtualAddress + (ulong)Math.Max(section.VirtualSize, section.RawSize))
                return section;
        }
        return null;
    }

    /// <summary>RVA → offset inside <see cref="Data"/>, or -1.</summary>
    public int FileOffsetOf(ulong rva)
    {
        var section = SectionOf(rva);
        if (section is null)
            return -1;

        ulong delta = rva - section.VirtualAddress;
        if (delta >= section.RawSize)
            return -1;                       // virtual tail, not backed by the file

        long offset = section.RawPointer + (long)delta;
        return offset >= 0 && offset < Data.Length ? (int)offset : -1;
    }

    public bool TryReadU32(ulong rva, out uint value)
    {
        int at = FileOffsetOf(rva);
        if (at < 0 || at + 4 > Data.Length)
        {
            value = 0;
            return false;
        }
        value = BitConverter.ToUInt32(Data, at);
        return true;
    }

    public bool TryReadU64(ulong rva, out ulong value)
    {
        int at = FileOffsetOf(rva);
        if (at < 0 || at + 8 > Data.Length)
        {
            value = 0;
            return false;
        }
        value = BitConverter.ToUInt64(Data, at);
        return true;
    }
}

public sealed record PeSection(
    string Name,
    uint VirtualAddress,
    uint VirtualSize,
    uint RawPointer,
    uint RawSize,
    uint Characteristics)
{
    private const uint ImageScnMemExecute = 0x20000000;
    private const uint ImageScnMemWrite = 0x80000000;

    public bool IsExecutable => (Characteristics & ImageScnMemExecute) != 0;
    public bool IsWritable => (Characteristics & ImageScnMemWrite) != 0;
    public ulong End => VirtualAddress + (ulong)Math.Max(VirtualSize, RawSize);

    public override string ToString() =>
        $"{Name} va=0x{VirtualAddress:X} size=0x{Math.Max(VirtualSize, RawSize):X}" +
        (IsExecutable ? " code" : "") + (IsWritable ? " rw" : "");
}
