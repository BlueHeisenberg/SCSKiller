using SCSKiller.Core.Genshin;

namespace SCSKiller.Core.Hoyo;

/// <summary>One bundle of a HoYoverse asset block file (Star Rail's ENCR, Zenless Zone Zero's mhy1), its tables read:
/// where it starts and ends in the file, its nodes (Unity files), and random reads of its uncompressed data.</summary>
public interface IHoyoBundle
{
    long Start { get; }
    long End { get; }
    IReadOnlyList<HoyoNode> Nodes { get; }
    byte[] Read(SafeFileHandleReader file, long offset, int count);
}

public sealed record HoyoNode(string Path, long Offset, long Size);
