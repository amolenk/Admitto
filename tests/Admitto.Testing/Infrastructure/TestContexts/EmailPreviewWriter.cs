using System.Text.Json;
using Amolenk.Admitto.Core.Email.Application.Sending;

namespace Amolenk.Admitto.Testing.Infrastructure.TestContexts;

/// <summary>Opt-in capture of test emails for local visual review; ordinary test runs write nothing.</summary>
public static class EmailPreviewWriter
{
    public const string DirectoryEnvironmentVariable = "ADMITTO_EMAIL_PREVIEW_DIRECTORY";

    public static async Task WriteAsync(string scenario, string source, EmailMessage message)
    {
        var directory = Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(directory))
            return;

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, scenario);
        await File.WriteAllTextAsync(path + ".html", message.HtmlBody);
        await File.WriteAllTextAsync(path + ".txt", message.TextBody);
        await File.WriteAllTextAsync(path + ".json", JsonSerializer.Serialize(new
        {
            scenario,
            source,
            subject = message.Subject,
            recipient = message.RecipientAddress,
            html = scenario + ".html",
            text = scenario + ".txt"
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
