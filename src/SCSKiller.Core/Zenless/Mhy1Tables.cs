// Tables from AnimeStudio (https://github.com/Escartem/AnimeStudio), AnimeStudio/Crypto/CryptoHelper.cs and MhyFile.cs.
// MIT License, Copyright (c) 2016 Radu and AnimeStudio contributors: see THIRD-PARTY-NOTICES.md.
namespace SCSKiller.Core.Zenless;

/// <summary>The tables of Zenless Zone Zero's mhy1 bundle scrambling (<see cref="Mhy1"/>), from the user's key file
/// (<see cref="Hoyo.HoyoKeys"/>).</summary>
static class Mhy1Tables
{
    public static byte[] ShiftRow => (Hoyo.HoyoKeys.Mhy1 ?? throw new InvalidDataException("no mhy1 keys")).ShiftRow;
    public static byte[] Key => (Hoyo.HoyoKeys.Mhy1 ?? throw new InvalidDataException("no mhy1 keys")).Key;
    public static byte[] Mul => (Hoyo.HoyoKeys.Mhy1 ?? throw new InvalidDataException("no mhy1 keys")).Mul;
    public static byte[] SBox => (Hoyo.HoyoKeys.Mhy1 ?? throw new InvalidDataException("no mhy1 keys")).SBox;
    public static byte[] RC4Key => (Hoyo.HoyoKeys.Mhy1 ?? throw new InvalidDataException("no mhy1 keys")).RC4Key;
}
