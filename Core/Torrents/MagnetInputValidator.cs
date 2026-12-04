using System;

namespace Stremio.Torrents;

public sealed record MagnetValidationResult(
    bool IsValid,
    MagnetDescriptor? Magnet,
    string Message);

public static class MagnetInputValidator
{
    public static MagnetValidationResult Validate(string input)
    {
        try
        {
            MagnetDescriptor magnet = MagnetDescriptor.Parse(input);
            return new MagnetValidationResult(true, magnet, string.Empty);
        }
        catch (FormatException)
        {
            return new MagnetValidationResult(false, null, "Magnet bağlantısı geçerli değil.");
        }
    }
}
