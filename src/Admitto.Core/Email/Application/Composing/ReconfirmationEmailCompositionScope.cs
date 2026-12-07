using Amolenk.Admitto.Core.Email.Domain.ValueObjects;
using Amolenk.Admitto.Core.Registrations.Contracts.ValueObjects;

namespace Amolenk.Admitto.Core.Email.Application.Composing;

internal sealed record ReconfirmationIntent(
    string FirstName,
    RegistrationId RegistrationId,
    IReadOnlyList<string> TicketTypes,
    IReadOnlyList<string> WaitlistedTicketTypes,
    bool HasCancellationRisk,
    bool IsFinalReminder,
    DateTimeOffset? ResponseDeadline,
    string TimeZone);

internal sealed record ReconfirmationEmailCompositionScope(
    TransactionalEmailContext Context,
    EmailTemplate Template,
    IEmailRenderer Renderer)
{
    public RenderedEmail Render(ReconfirmationIntent intent)
    {
        var links = Context.GetLinks(intent.RegistrationId);
        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["first_name"] = intent.FirstName,
            ["ticket_types"] = intent.TicketTypes,
            ["waitlisted_ticket_types"] = intent.WaitlistedTicketTypes,
            ["has_cancellation_risk"] = intent.HasCancellationRisk,
            ["is_final_reminder"] = intent.IsFinalReminder,
            ["response_deadline"] = intent.ResponseDeadline is { } deadline
                ? TransactionalEmailComposer.FormatWithTimeZone(deadline, intent.TimeZone)
                : null,
            ["event_name"] = Context.EventName,
            ["reconfirm_link"] = links.ReconfirmLink,
            ["cancel_link"] = links.CancelLink,
            ["event_website"] = Context.WebsiteUrl,
            ["accent_color"] = Context.AccentColor.Value,
            ["font_family"] = EmailFontFamily.Default
        };
        return Renderer.Render(Template, parameters);
    }
}
