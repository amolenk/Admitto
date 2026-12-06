using Amolenk.Admitto.Api.Tests.Infrastructure;
using Amolenk.Admitto.Api.Tests.Infrastructure.Hosting;
using Amolenk.Admitto.Core.Email.Application.Projections.EventEmailContext;
using Amolenk.Admitto.Core.Email.Contracts.IntegrationEvents;
using Amolenk.Admitto.Core.Registrations.Contracts;
using Amolenk.Admitto.Core.Registrations.Contracts.ValueObjects;
using Amolenk.Admitto.Core.Registrations.Domain.Entities;
using Amolenk.Admitto.Core.Registrations.Domain.ValueObjects;
using Amolenk.Admitto.Core.Shared.Infrastructure.Persistence.Outbox;
using Amolenk.Admitto.Core.Shared.Kernel.ValueObjects;
using Microsoft.EntityFrameworkCore;
using TeamBuilder = Amolenk.Admitto.Testing.Builders.Organization.Application.TeamBuilder;

namespace Amolenk.Admitto.Api.Tests.Registrations.ReconfirmWaitlistHandoff;

internal sealed class ReconfirmWaitlistHandoffFixture
{
    public TeamId TeamId { get; private set; }
    public TicketedEventId EventId { get; } = TicketedEventId.New();
    public string EventSlug { get; private set; } = string.Empty;
    public IReadOnlyList<TicketTypeId> WorkshopIds { get; } = [TicketTypeId.New(), TicketTypeId.New()];
    public List<RegistrationId> ExpiringRegistrationIds { get; } = [];
    public RegistrationId ReconfirmedRegistrationId { get; private set; }
    public List<RegistrationId> WaitingRegistrationIds { get; } = [];

    private ReconfirmWaitlistHandoffFixture() { }

    public static ReconfirmWaitlistHandoffFixture TwoWorkshopsWithWaitingAttendees() => new();

    public string PartnerRoute(RegistrationId registrationId) =>
        $"/api/events/{EventSlug}/registrations/{registrationId.Value}";

    public async Task SetupAsync(EndToEndTestEnvironment environment)
    {
        var now = DateTimeOffset.UtcNow;
        var team = new TeamBuilder().Build();
        TeamId = team.Id;
        var ticketedEvent = TicketedEvent.Create(
            CreationRequestId.From(Guid.NewGuid()), EventId, TeamId,
            EventName.From("Workshop handoff"), AbsoluteUrl.From("https://example.com"),
            AbsoluteUrl.From("https://tickets.example.com"), now.AddDays(10), now.AddDays(11),
            TimeZoneId.From("UTC"));
        EventSlug = ticketedEvent.PublicSlug.Value;
        ticketedEvent.ConfigureRegistrationPolicy(
            TicketedEventRegistrationPolicy.Create(now.AddDays(-10), now.AddDays(5)));
        ticketedEvent.ConfigureReconfirmPolicy(
            TicketedEventReconfirmPolicy.Create(now.AddDays(-3), now.AddHours(-1), TimeSpan.FromHours(1)));

        var catalog = TicketCatalog.Create(EventId, TeamId);
        foreach (var workshopId in WorkshopIds)
            catalog.AddTicketType(workshopId, TicketTypeName.From($"Workshop {workshopId.Value}"), [],
                3, waitlistEnabled: true, maxReconfirmationEmails: ReconfirmationEmailLimit.From(1));

        var registrations = new List<Registration>();
        for (var index = 0; index < 3; index++)
        {
            var registration = Registration.Create(TeamId, EventId,
                EmailAddress.From($"registered{index}@example.com"), FirstName.From("Registered"),
                LastName.From($"Attendee{index}"), catalog.Claim(WorkshopIds, ClaimMode.Public),
                registeredAt: now.AddDays(-5));
            if (index == 2)
            {
                registration.Reconfirm(now.AddHours(-2));
                ReconfirmedRegistrationId = registration.Id;
            }
            else
                ExpiringRegistrationIds.Add(registration.Id);
            registrations.Add(registration);
        }

        var waitlists = WorkshopIds.Select(id => Waitlist.Create(EventId, id, TeamId)).ToList();
        for (var index = 0; index < 2; index++)
        {
            var registration = Registration.Create(TeamId, EventId,
                EmailAddress.From($"waiting{index}@example.com"), FirstName.From("Waiting"),
                LastName.From($"Attendee{index}"), [], registeredAt: now.AddDays(-4),
                waitlistedTickets: catalog.DescribeTicketTypes(WorkshopIds));
            registrations.Add(registration);
            WaitingRegistrationIds.Add(registration.Id);
            foreach (var waitlist in waitlists)
                waitlist.AddEntry(registration.Email, now.AddDays(-4).AddMinutes(index), catalog, registration.Id);
        }

        await environment.OrganizationDatabase.SeedAsync(db =>
        {
            db.Teams.Add(team);
            db.ApiKeys.Add(ApiKeyTestHelper.CreateApiKeyEntity(TeamId));
        });
        await environment.RegistrationsDatabase.SeedAsync(db =>
        {
            db.TicketedEvents.Add(ticketedEvent);
            db.TicketCatalogs.Add(catalog);
            db.Registrations.AddRange(registrations);
            db.Waitlists.AddRange(waitlists);
        });
        await environment.EmailDatabase.SeedAsync(db =>
        {
            var context = EventEmailContextView.CreatePartial(TeamId, EventId, now);
            // This test starts at the evaluator's durable output, not its recurring timer.
            // Keep the projected policy absent so the real scheduler cannot race the test.
            context.UpdateEventContext(0, ticketedEvent.Name.Value, ticketedEvent.WebsiteUrl.Value,
                ticketedEvent.PublicSlug.Value, "UTC", 2, null, false, now);
            db.EventEmailContexts.Add(context);
        });
    }

    public async Task EnqueueExpiryAsync(EndToEndTestEnvironment environment, CancellationToken ct)
    {
        var db = environment.RegistrationsDatabase.Context;
        var catalog = await db.TicketCatalogs.AsNoTracking().SingleAsync(c => c.Id == EventId, ct);
        var registered = await db.Registrations.AsNoTracking()
            .Where(r => r.EventId == EventId && r.Status == RegistrationStatus.Registered).ToListAsync(ct);
        var references = registered.Select(r => new ReconfirmAutoExpiredRegistrationReference(
            r.Id.Value, r.RegistrationCycleId.Value, r.Version, catalog.Version,
            r.Tickets.Select(t => t.Id.Value).ToList())).ToList();
        var expired = new ReconfirmAutoExpiredIntegrationEvent(TeamId.Value, EventId.Value,
            registered.Select(r => r.Id.Value).ToList(), references);

        // The real Worker retry scanner dispatches the same persisted event that
        // the reconfirmation evaluator produces, through Service Bus and normal UoW handling.
        await environment.EmailDatabase.SeedAsync(emailDb =>
            emailDb.OutboxMessages.Add(OutboxMessage.From(expired, DateTimeOffset.UtcNow.AddMinutes(-1))));
    }
}
