// Tables from AnimeStudio (https://github.com/Escartem/AnimeStudio), AnimeStudio/Crypto/CryptoHelper.cs.
// MIT License, Copyright (c) 2016 Radu and AnimeStudio contributors: see THIRD-PARTY-NOTICES.md.
namespace SCSKiller.Core.StarRail;

/// <summary>The tables of Honkai: Star Rail's Mr0k block encryption (<see cref="Mr0k"/>), from the user's key file
/// (<see cref="Hoyo.HoyoKeys"/>).</summary>
static class Mr0kTables
{
    public static byte[] BlockKey => (Hoyo.HoyoKeys.Mr0kKeys ?? throw new InvalidDataException("no Mr0k keys")).BlockKey;
    public static byte[] ExpansionKey => (Hoyo.HoyoKeys.Mr0kKeys ?? throw new InvalidDataException("no Mr0k keys")).ExpansionKey;
    public static byte[] InitVector => (Hoyo.HoyoKeys.Mr0kKeys ?? throw new InvalidDataException("no Mr0k keys")).InitVector;
}
