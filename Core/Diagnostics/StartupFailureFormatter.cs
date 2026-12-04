using System;
using System.Text;

namespace Stremio.Diagnostics;

public static class StartupFailureFormatter
{
    public static string Format(
        Exception exception,
        bool includeTechnicalDetails = false)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var message = new StringBuilder(
            "Uygulama başlangıç sırasında durdu.\n" +
            "Lütfen bu ekranın fotoğrafını paylaşın.\n");

        Exception? current = exception;
        int depth = 0;
        while (current is not null && depth < 4)
        {
            message.Append('\n');
            message.Append(depth == 0 ? "Hata" : $"İç hata {depth}");
            message.Append(": ");
            message.Append(current.GetType().Name);
            message.Append("\nHRESULT: 0x");
            message.Append(current.HResult.ToString("X8"));
            if (includeTechnicalDetails)
            {
                message.Append("\nMesaj: ");
                message.Append(current.Message);
                if (!string.IsNullOrWhiteSpace(current.StackTrace))
                {
                    message.Append("\nStack: ");
                    message.Append(current.StackTrace);
                }
            }

            current = current.InnerException;
            depth++;
        }

        return message.ToString();
    }
}
