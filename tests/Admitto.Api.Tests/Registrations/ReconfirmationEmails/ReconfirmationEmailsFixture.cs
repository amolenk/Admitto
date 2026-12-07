using Amolenk.Admitto.Api.Tests.Infrastructure;
using Amolenk.Admitto.Api.Tests.Infrastructure.Hosting;
using Amolenk.Admitto.Core.Email.Application.Projections.EventEmailContext;
using Amolenk.Admitto.Core.Email.Domain.ValueObjects;
using Amolenk.Admitto.Core.Registrations.Contracts.IntegrationEvents;
using Amolenk.Admitto.Core.Registrations.Contracts.ValueObjects;
using Amolenk.Admitto.Core.Registrations.Domain.Entities;
using Amolenk.Admitto.Core.Registrations.Domain.ValueObjects;
using Amolenk.Admitto.Core.Shared.Kernel.ValueObjects;
using Microsoft.EntityFrameworkCore;
using TeamBuilder = Amolenk.Admitto.Testing.Builders.Organization.Application.TeamBuilder;

namespace Amolenk.Admitto.Api.Tests.Registrations.ReconfirmationEmails;

internal sealed class ReconfirmationEmailsFixture
{
    public TicketedEventId EventId { get; } = TicketedEventId.New();
    public RegistrationId AttendeeId { get; private set; }
    public string EventSlug { get; private set; } = string.Empty;
    private ReconfirmationEmailsFixture() { }
    public static ReconfirmationEmailsFixture WithMixedTicketsAndWaitlists() => new();

    public async Task<DateTimeOffset> WaitForReminderSentAtAsync(EndToEndTestEnvironment environment, CancellationToken ct)
    {
        var timeout = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < timeout)
        {
            var sentAt = await environment.EmailDatabase.Context.EmailLog.AsNoTracking()
                .Where(log => log.RegistrationId == AttendeeId && log.Status == EmailLogStatus.Sent)
                .Select(log => log.SentAt)
                .SingleOrDefaultAsync(ct);
            if (sentAt is { } instant)
                return instant;
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        }
        throw new TimeoutException("The reconfirmation email was not recorded as sent.");
    }

    public async Task SetupAsync(EndToEndTestEnvironment environment)
    {
        var now = DateTimeOffset.UtcNow;
        var team = new TeamBuilder().Build();
        var ticketedEvent = TicketedEvent.Create(CreationRequestId.From(Guid.NewGuid()), EventId, team.Id,
            EventName.From("Reconfirmation event"), AbsoluteUrl.From("https://example.com"),
            AbsoluteUrl.From("https://tickets.example.com"), now.AddDays(10), now.AddDays(11),
            TimeZoneId.From("Europe/Amsterdam"));
        EventSlug = ticketedEvent.PublicSlug.Value;
        ticketedEvent.ConfigureReconfirmPolicy(TicketedEventReconfirmPolicy.Create(
            now.AddDays(-1), now.AddDays(2), TimeSpan.FromHours(1)));
        var catalog = TicketCatalog.Create(EventId, team.Id);
        var conference = TicketTypeId.New();
        var workshop = TicketTypeId.New();
        catalog.AddTicketType(conference, TicketTypeName.From("Conference"), [], null);
        catalog.AddTicketType(workshop, TicketTypeName.From("Workshop A"), [], null,
            maxReconfirmationEmails: ReconfirmationEmailLimit.From(1));
        var attendee = Registration.Create(team.Id, EventId, EmailAddress.From("mixed@example.com"),
            FirstName.From("Alice"), LastName.From("Attendee"), catalog.Claim([conference, workshop], ClaimMode.Public),
            registeredAt: now.AddDays(-3));
        AttendeeId = attendee.Id;
        var waitlistOnly = Registration.Create(team.Id, EventId, EmailAddress.From("waitlistonly@example.com"),
            FirstName.From("Waiting"), LastName.From("Attendee"), [], registeredAt: now.AddDays(-3));
        var waitlists = new List<Waitlist>();
        foreach (var name in new[] { "Workshop B", "Workshop C" })
        {
            var id = TicketTypeId.New();
            catalog.AddTicketType(id, TicketTypeName.From(name), [], 1, waitlistEnabled: true);
            var waitlist = Waitlist.Create(EventId, id, team.Id);
            waitlist.AddEntry(attendee.Email, now.AddDays(-2), catalog, attendee.Id);
            waitlist.AddEntry(waitlistOnly.Email, now.AddDays(-2), catalog, waitlistOnly.Id);
            waitlists.Add(waitlist);
        }

        await environment.OrganizationDatabase.SeedAsync(db =>
        {
            db.Teams.Add(team);
            db.ApiKeys.Add(ApiKeyTestHelper.CreateApiKeyEntity(team.Id));
        });
        await environment.RegistrationsDatabase.SeedAsync(db =>
        {
            db.TicketedEvents.Add(ticketedEvent);
            db.TicketCatalogs.Add(catalog);
            db.Registrations.AddRange(attendee, waitlistOnly);
            db.Waitlists.AddRange(waitlists);
        });
        // AuditInterceptor stamps new rows with wall-clock time, so age the
        // persisted registrations before enabling recurring reminder evaluation.
        await environment.RegistrationsDatabase.Context.Registrations
            .Where(r => r.EventId == EventId)
            .ExecuteUpdateAsync(update => update.SetProperty(r => r.CreatedAt, now.AddDays(-3)));
        await environment.EmailDatabase.SeedAsync(db =>
        {
            var context = EventEmailContextView.CreatePartial(team.Id, EventId, now);
            context.UpdateEventContext(0, ticketedEvent.Name.Value, ticketedEvent.WebsiteUrl.Value,
                EventSlug, ticketedEvent.TimeZone.Value, 4,
                new TicketedEventReconfirmPolicySnapshot(now.AddDays(-1), now.AddDays(2), 1, null, null), false, now);
            db.EventEmailContexts.Add(context);
        });
    }
}
