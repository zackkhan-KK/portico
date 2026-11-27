// W2.9 red stub: no ZipCrypto writer yet.
namespace Portico.Api.Features.Scanning;

public sealed record ZipPart(string Name, byte[] Content, bool Encrypted);

public static class ZipCryptoZip
{
    public static byte[] Build(IReadOnlyList<ZipPart> parts, string password = "canary") => [];
}
