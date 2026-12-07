using Amolenk.Admitto.Core.Email.Application.Composing;
using Amolenk.Admitto.Core.Email.Domain.Entities;
using Amolenk.Admitto.Core.Email.Domain.ValueObjects;
using Amolenk.Admitto.Core.Registrations.Contracts;
using Amolenk.Admitto.Core.Registrations.Contracts.IntegrationEvents;
using Amolenk.Admitto.Core.Registrations.Contracts.ValueObjects;
using Amolenk.Admitto.Core.Shared.Kernel.ValueObjects;
using Amolenk.Admitto.Testing.Builders.Email.Application;
using NSubstitute;

namespace Amolenk.Admitto.Core.IntegrationTests.Email.Application.Jobs;

internal sealed class ReconfirmationReminderFixture
{
    public TeamId TeamId { get; } = TeamId.New();
    public TicketedEventId EventId { get; } = TicketedEventId.New();
    public DateTimeOffset Now { get; } = new(2030, 6, 1, 10, 0, 30, TimeSpan.Zero);
    public IRegistrationsFacade Facade { get; } = Substitute.For<IRegistrationsFacade>();
    public ReconfirmDeliveryState.Allowed DeliveryState { get; private set; } = default!;
    private readonly int? _maximum;
    private readonly int _successfulCount;
    private readonly bool _shortWindow;
    private readonly bool _waitlisted;

    private ReconfirmationReminderFixture(int? maximum, int successfulCount, bool shortWindow, bool waitlisted)
    {
        _maximum = maximum;
        _successfulCount = successfulCount;
        _shortWindow = shortWindow;
        _waitlisted = waitlisted;
    }

    public static ReconfirmationReminderFixture WithReminder(
        int? maximum, int successfulCount = 0, bool shortWindow = false, bool waitlisted = false) =>
        new(maximum, successfulCount, shortWindow, waitlisted);

    public async Task SetupAsync(IntegrationTestEnvironment environment)
    {
        var candidate = new RegistrationListItemDto(Guid.NewGuid(), "alice@example.com", "Alice", "Test",
            [Guid.NewGuid()], new Dictionary<string, string>(), Now.AddDays(-10), Guid.NewGuid(), 1, 1,
            RegistrationStatus.Registered, false, null, _maximum);
        var closesAt = _shortWindow ? Now.AddMinutes(30) : Now.AddDays(2);
        Facade.GetRegistrationsAsync(TeamId.Value, EventId.Value,
                Arg.Any<QueryRegistrationsDto>(), Arg.Any<CancellationToken>()).Returns([candidate]);
        DeliveryState = new ReconfirmDeliveryState.Allowed(candidate.CreatedAt, TimeSpan.FromHours(1), _maximum,
            closesAt, closesAt, "Europe/Amsterdam", ["Conference", "Workshop A"],
            _waitlisted ? ["Workshop B", "Workshop C"] : []);
        Facade.GetReconfirmDeliveryStateAsync(TeamId.Value, EventId.Value,
                Arg.Any<ReconfirmDeliveryQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => DeliveryState);

        await environment.EmailDatabase.SeedAsync(db =>
        {
            db.EventEmailContexts.Add(new EventEmailContextViewBuilder().ForTeam(TeamId).ForEvent(EventId)
                .At(Now).WithWindow(Now.AddDays(-5), closesAt).WithMinEmailIntervalHours(1).Build());
            for (var index = 0; index < _successfulCount; index++)
                db.EmailLog.Add(Log(candidate, Now.AddDays(-4).AddHours(index), EmailLogStatus.Sent));
            // Failed attempts and successful messages from an earlier cycle do not advance the reminder number.
            db.EmailLog.Add(Log(candidate, Now.AddDays(-2), EmailLogStatus.Failed));
            db.EmailLog.Add(Log(candidate with { RegistrationCycleId = Guid.NewGuid() }, Now.AddDays(-3), EmailLogStatus.Sent));
        });
    }

    public void ChangeMaximum(int maximum) =>
        DeliveryState = DeliveryState with { EffectiveMaxReconfirmationEmails = maximum };

    public void RenameTickets(string confirmed, string waitlisted) =>
        DeliveryState = DeliveryState with { TicketTypes = [confirmed], WaitlistedTicketTypes = [waitlisted] };

    public async Task CloseCampaignAtAsync(IntegrationTestEnvironment environment, DateTimeOffset closesAt)
    {
        DeliveryState = DeliveryState with { PolicyClosesAt = closesAt, DeliveryCutoffAt = closesAt };
        await environment.EmailDatabase.SeedAsync(db =>
            db.EventEmailContexts.Find(TeamId, EventId)!.UpdateReconfirmPolicy(1,
                new TicketedEventReconfirmPolicySnapshot(Now.AddDays(-5), closesAt, 1, null, null), Now));
    }

    private EmailLog Log(RegistrationListItemDto candidate, DateTimeOffset at, EmailLogStatus status) =>
        EmailLog.Create(TeamId, EventId, $"reconfirm:{Guid.NewGuid():N}", EmailAddress.From(candidate.Email),
            BuiltInEmailTemplateNames.Reconfirmation, "Please reconfirm", status,
            status == EmailLogStatus.Sent ? at : null, at,
            registrationId: RegistrationId.From(candidate.RegistrationId),
            registrationCycleId: RegistrationCycleId.From(candidate.RegistrationCycleId));
}
