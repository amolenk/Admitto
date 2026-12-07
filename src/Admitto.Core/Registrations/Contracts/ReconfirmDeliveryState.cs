namespace Amolenk.Admitto.Core.Registrations.Contracts;

public enum ReconfirmDeliverySuppression
{
    EventNotActive,
    PolicyDisabled,
    OutsideWindow,
    QuietHours,
    InvalidTimeZone,
    RegistrationNotFound,
    RegistrationCancelled,
    RegistrationReconfirmed,
    RegistrationCycleChanged,
    TicketSelectionChanged,
}

/// <summary>
/// Live Registrations-owned result used by Email immediately before a
/// reconfirmation is delivered. Allowed responses carry eligibility and
/// attendee-specific content facts; suppressed responses carry no partial data.
/// </summary>
public abstract record ReconfirmDeliveryState
{
    public sealed record Allowed(
        DateTimeOffset RegistrationCreatedAt,
        TimeSpan MinimumEmailInterval,
        int? EffectiveMaxReconfirmationEmails,
        DateTimeOffset DeliveryCutoffAt,
        DateTimeOffset PolicyClosesAt,
        string TimeZone,
        IReadOnlyList<string> TicketTypes,
        IReadOnlyList<string> WaitlistedTicketTypes) : ReconfirmDeliveryState;

    public sealed record Suppressed(ReconfirmDeliverySuppression Reason) : ReconfirmDeliveryState;
}
