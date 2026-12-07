using System.Text.Json;
using Amolenk.Admitto.Core.Email;
using Amolenk.Admitto.Core.Email.Application.Jobs;
using Amolenk.Admitto.Core.Email.Application.Persistence;
using Amolenk.Admitto.Core.Email.Application.Sending;
using Amolenk.Admitto.Core.Email.Application.Sending.Settings;
using Amolenk.Admitto.Core.Email.Application.Composing;
using Amolenk.Admitto.Core.Email.Application.UseCases.Emails.PrepareEmailDelivery;
using Amolenk.Admitto.Core.Email.Contracts.IntegrationEvents;
using Amolenk.Admitto.Core.Email.Domain.Entities;
using Amolenk.Admitto.Core.Email.Domain.ValueObjects;
using Amolenk.Admitto.Core.Email.Infrastructure.Persistence;
using Amolenk.Admitto.Core.IntegrationTests.Email.Application.Jobs.Fakes;
using Amolenk.Admitto.Core.Registrations.Contracts;
using Amolenk.Admitto.Core.Registrations.Contracts.ValueObjects;
using Amolenk.Admitto.Core.Shared.Application.Persistence;
using Amolenk.Admitto.Core.Shared.Application.Messaging;
using Amolenk.Admitto.Core.Shared.Infrastructure.Persistence;
using Amolenk.Admitto.Core.Shared.Infrastructure.Persistence.Outbox;
using Amolenk.Admitto.Core.Shared.Kernel.ValueObjects;
using Amolenk.Admitto.Testing.Builders.Email.Application;
using Amolenk.Admitto.Testing.Builders.Email.Domain;
using Amolenk.Admitto.Testing.Infrastructure.TestContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Quartz;

namespace Amolenk.Admitto.Core.IntegrationTests.Email.Application.Jobs;

[TestClass]
public sealed class SendReconfirmationEmailsJobTests : AspireIntegrationTestBase
{
    private static readonly TeamId TeamId = TeamId.New();
    private FakeSmtpBatchSender _lastSender = default!;
    private int _eventCompositionScopeCreations;

    // Given a final reminder starting at thirty seconds past the minute and completing one second later
    // When the reminder is sent and a later evaluation reaches cancellation eligibility
    // Then the advertised deadline has already passed before cancellation can be requested
    [TestMethod]
    public async ValueTask Execute_FinalReminderWithPartialMinute_AdvertisesDeadlineBeforeCancellationEligibility()
    {
        var fixture = ReconfirmationReminderFixture.WithReminder(1);
        await fixture.SetupAsync(Environment);
        var clock = new FakeTimeProvider(fixture.Now);
        var job = BuildJob(fixture.Facade, clock);
        _lastSender.OnBeforeSendAsync = _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return Task.CompletedTask;
        };

        await job.Execute(JobContext());

        var message = _lastSender.SentMessages.ShouldHaveSingleItem();
        message.TextBody.ShouldContain("1 June 2030, 13:00 (Europe/Amsterdam)");
        message.HtmlBody.ShouldContain("1 June 2030, 13:00 (Europe/Amsterdam)");
        var sentAt = (await LoadEmailLogsAsync()).Single(log => log.SentAt >= fixture.Now).SentAt!.Value;
        var displayedDeadline = fixture.Now.AddHours(1).AddSeconds(-30);
        displayedDeadline.ShouldBeLessThanOrEqualTo(sentAt.AddHours(1));

        clock.SetUtcNow(sentAt.AddHours(1).AddTicks(-1));
        await BuildJob(fixture.Facade, clock).Execute(JobContext());
        (await LoadOutboxMessagesAsync()).ShouldBeEmpty();
        clock.SetUtcNow(fixture.Now.AddHours(1).AddSeconds(15));
        await BuildJob(fixture.Facade, clock).Execute(JobContext());

        (await LoadOutboxMessagesAsync()).ShouldHaveSingleItem();
        clock.GetUtcNow().ShouldBeGreaterThan(displayedDeadline);
        clock.GetUtcNow().ShouldBeLessThan(displayedDeadline.AddMinutes(1));
    }

    // Given campaign close within the minute containing a final reminder's full-precision response deadline
    // When the deadline is considered for display
    // Then it is shown only if the full response period fits before close regardless of display rounding
    [TestMethod]
    [DataRow(-1, false)]
    [DataRow(0, true)]
    [DataRow(29, true)]
    public async ValueTask Execute_FinalReminderAtCampaignBoundary_ChecksFullPrecisionBeforeRounding(int seconds, bool hasDeadline)
    {
        var fixture = ReconfirmationReminderFixture.WithReminder(1);
        await fixture.SetupAsync(Environment);
        await fixture.CloseCampaignAtAsync(Environment, fixture.Now.AddHours(1).AddSeconds(seconds));

        await BuildJob(fixture.Facade, new FakeTimeProvider(fixture.Now)).Execute(JobContext());

        var message = _lastSender.SentMessages.ShouldHaveSingleItem();
        foreach (var body in new[] { message.TextBody, message.HtmlBody })
            body.Contains("1 June 2030, 13:00 (Europe/Amsterdam)", StringComparison.Ordinal).ShouldBe(hasDeadline);
    }

    // Given held tickets with a reminder limit and unrelated failed or old-cycle attempts
    // When a reminder is delivered
    // Then every reminder warns of whole-registration cancellation and only the limit-reaching one is final
    [TestMethod]
    [DataRow(3, 0, false)]
    [DataRow(3, 1, false)]
    [DataRow(3, 2, true)]
    [DataRow(1, 0, true)]
    public async ValueTask Execute_LimitedTickets_WarnsAndMarksOnlyFinalReminder(int maximum, int sent, bool final)
    {
        var fixture = ReconfirmationReminderFixture.WithReminder(maximum, sent);
        await fixture.SetupAsync(Environment);

        await BuildJob(fixture.Facade, new FakeTimeProvider(fixture.Now)).Execute(JobContext());

        var message = _lastSender.SentMessages.ShouldHaveSingleItem();
        message.Subject.StartsWith("Final reminder:", StringComparison.Ordinal).ShouldBe(final);
        foreach (var body in new[] { message.TextBody, message.HtmlBody })
        {
            body.ShouldContain("your entire registration may be cancelled, including all confirmed tickets");
            body.Contains("This is your final reconfirmation reminder.", StringComparison.Ordinal).ShouldBe(final);
            body.Contains("1 June 2030, 13:00 (Europe/Amsterdam)", StringComparison.Ordinal).ShouldBe(final);
        }
        (await LoadEmailLogsAsync()).Single(log => log.SentAt >= fixture.Now).Subject.ShouldBe(message.Subject);
        await EmailPreviewWriter.WriteAsync($"limited-{maximum}-reminder-{sent + 1}",
            "Integration test: real composition, fake SMTP", message);
    }

    // Given a final reminder whose full response period extends beyond campaign close
    // When the reminder is delivered
    // Then it remains final but does not invent a cancellation deadline
    [TestMethod]
    public async ValueTask Execute_FinalReminderNearCampaignClose_OmitsResponseDeadline()
    {
        var fixture = ReconfirmationReminderFixture.WithReminder(1, shortWindow: true);
        await fixture.SetupAsync(Environment);

        await BuildJob(fixture.Facade, new FakeTimeProvider(fixture.Now)).Execute(JobContext());

        var message = _lastSender.SentMessages.ShouldHaveSingleItem();
        message.Subject.ShouldStartWith("Final reminder:");
        message.TextBody.ShouldNotContain("Please reconfirm by");
        message.HtmlBody.ShouldNotContain("Please reconfirm by");
        await EmailPreviewWriter.WriteAsync("final-without-deadline",
            "Integration test: full response period extends beyond campaign close", message);
    }

    // Given only held tickets without a reminder limit
    // When the attendee receives a reconfirmation email
    // Then it contains neither a cancellation warning nor irrelevant waitlist language
    [TestMethod]
    public async ValueTask Execute_UnlimitedTickets_OmitsCancellationWarningAndWaitlistSection()
    {
        var fixture = ReconfirmationReminderFixture.WithReminder(null);
        await fixture.SetupAsync(Environment);

        await BuildJob(fixture.Facade, new FakeTimeProvider(fixture.Now)).Execute(JobContext());

        var message = _lastSender.SentMessages.ShouldHaveSingleItem();
        message.Subject.ShouldNotContain("Final reminder");
        foreach (var body in new[] { message.TextBody, message.HtmlBody })
        {
            body.ShouldNotContain("may be cancelled");
            body.ShouldNotContain("waiting lists");
            body.ShouldContain("Conference");
            body.ShouldContain("Workshop A");
        }
        await EmailPreviewWriter.WriteAsync("unlimited-no-cancellation-warning",
            "Integration test: real composition, fake SMTP", message);
    }

    // Given an attendee holding tickets and waiting for two other workshops
    // When any reconfirmation reminder is delivered
    // Then confirmed tickets and waitlists are separate and offers must still be received and claimed
    [TestMethod]
    [DataRow(0)]
    [DataRow(2)]
    public async ValueTask Execute_MixedTicketsAndWaitlists_ExplainsThatReconfirmingDoesNotGuaranteeAPlace(int sent)
    {
        var fixture = ReconfirmationReminderFixture.WithReminder(3, sent, waitlisted: true);
        await fixture.SetupAsync(Environment);

        await BuildJob(fixture.Facade, new FakeTimeProvider(fixture.Now)).Execute(JobContext());

        var message = _lastSender.SentMessages.ShouldHaveSingleItem();
        foreach (var body in new[] { message.TextBody, message.HtmlBody })
        {
            body.ShouldContain("Reconfirming confirms your attendance for these confirmed tickets only:");
            body.ShouldContain("Conference");
            body.ShouldContain("Workshop A");
            body.ShouldContain("You remain on the waiting lists for:");
            body.ShouldContain("Workshop B");
            body.ShouldContain("Workshop C");
            body.ShouldContain("Reconfirming does not guarantee a place for any waitlisted ticket.");
            body.ShouldContain("we'll email you an offer, which you'll need to claim.");
        }
        await EmailPreviewWriter.WriteAsync($"waitlists-reminder-{sent + 1}",
            "Integration test: confirmed tickets plus two active waitlists, fake SMTP", message);
    }

    // Given confirmed and waitlisted ticket names containing HTML characters
    // When the reconfirmation email is rendered
    // Then HTML displays the literal names safely and plain text preserves the names
    [TestMethod]
    public async ValueTask Execute_TicketNamesContainHtml_EscapesHtmlButPreservesPlainText()
    {
        var fixture = ReconfirmationReminderFixture.WithReminder(1);
        await fixture.SetupAsync(Environment);
        fixture.RenameTickets("<b>Conference</b>", "<i>Workshop</i>");

        await BuildJob(fixture.Facade, new FakeTimeProvider(fixture.Now)).Execute(JobContext());

        var message = _lastSender.SentMessages.ShouldHaveSingleItem();
        message.HtmlBody.ShouldContain("&lt;b&gt;Conference&lt;/b&gt;");
        message.HtmlBody.ShouldContain("&lt;i&gt;Workshop&lt;/i&gt;");
        message.HtmlBody.ShouldNotContain("<b>Conference</b>");
        message.TextBody.ShouldContain("<b>Conference</b>");
        message.TextBody.ShouldContain("<i>Workshop</i>");
    }

    // Given a failed final reminder whose held-ticket limit is raised before retry
    // When SMTP delivery is retried
    // Then content is recomposed from live policy facts and the logged subject matches the delivered email
    [TestMethod]
    public async ValueTask Execute_MaximumChangesDuringSmtpRetry_RecomposesReminderAndAuditsDeliveredSubject()
    {
        var fixture = ReconfirmationReminderFixture.WithReminder(1);
        await fixture.SetupAsync(Environment);
        var job = BuildJob(fixture.Facade, new FakeTimeProvider(fixture.Now));
        var attempts = 0;
        _lastSender.OnBeforeSendAsync = message =>
        {
            if (++attempts == 1)
            {
                message.Subject.ShouldStartWith("Final reminder:");
                fixture.ChangeMaximum(3);
                throw new InvalidOperationException("Transient SMTP failure");
            }
            return Task.CompletedTask;
        };

        await job.Execute(JobContext());

        var delivered = _lastSender.SentMessages.ShouldHaveSingleItem();
        delivered.Subject.ShouldNotContain("Final reminder");
        delivered.TextBody.ShouldNotContain("Please reconfirm by");
        delivered.TextBody.ShouldContain("your entire registration may be cancelled");
        (await LoadEmailLogsAsync()).Single(log => log.SentAt >= fixture.Now).Subject.ShouldBe(delivered.Subject);
    }

    // Given a failed final reminder whose retry begins too close to campaign close
    // When SMTP delivery is retried after a delay
    // Then it omits the earlier response deadline instead of shortening the remaining response period
    [TestMethod]
    public async ValueTask Execute_SmtpRetryCrossesResponsePeriodBoundary_RecomputesDeadline()
    {
        var fixture = ReconfirmationReminderFixture.WithReminder(1);
        await fixture.SetupAsync(Environment);
        var clock = new FakeTimeProvider(fixture.Now);
        var job = BuildJob(fixture.Facade, clock);
        var attempts = 0;
        _lastSender.OnBeforeSendAsync = message =>
        {
            if (++attempts == 1)
            {
                message.TextBody.ShouldContain("Please reconfirm by");
                clock.Advance(TimeSpan.FromHours(47.5));
                throw new InvalidOperationException("Transient SMTP failure");
            }
            return Task.CompletedTask;
        };

        await job.Execute(JobContext());

        var delivered = _lastSender.SentMessages.ShouldHaveSingleItem();
        delivered.Subject.ShouldStartWith("Final reminder:");
        delivered.TextBody.ShouldNotContain("Please reconfirm by");
        delivered.HtmlBody.ShouldNotContain("Please reconfirm by");
    }

    // Given an active policy and an attendee who registered too recently
    // When the stable hourly evaluator runs
    // Then no reconfirmation email is claimed
    [TestMethod]
    public async ValueTask Execute_AttendeeRegisteredRecently_ExcludedFromReconfirmation()
    {
        var eventId = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        await SeedPolicyAsync(eventId, now);
        var facade = FacadeReturning(eventId, [RegistrationItem(Guid.NewGuid(), "alice@example.com", now.AddHours(-10))]);
        var logger = new RecordingLogger<SendReconfirmationEmailsJob>();

        await BuildJob(facade, new FakeTimeProvider(now), logger: logger).Execute(JobContext());

        (await LoadEmailLogsAsync()).ShouldBeEmpty();
        var completion = CompletionLog(logger);
        completion.Properties["CandidatesDeferred"].ShouldBe(1);
    }

    // Given an active policy and a sent reconfirm email inside the minimum interval
    // When the stable hourly evaluator runs
    // Then the attendee is not included in a new reconfirmation email attempt
    [TestMethod]
    public async ValueTask Execute_AttendeeReceivedReconfirmRecently_ExcludedFromReconfirmation()
    {
        var eventId = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        var attendeeId = Guid.NewGuid();
        var cycleId = Guid.NewGuid();
        await SeedPolicyAsync(eventId, now);
        await Environment.EmailDatabase.SeedAsync(db =>
            db.EmailLog.Add(ReconfirmEmailLog(eventId, attendeeId, "alice@example.com", now.AddHours(-10),
                registrationCycleId: cycleId)));
        var facade = FacadeReturning(eventId, [RegistrationItem(attendeeId, "alice@example.com", now.AddHours(-72), cycleId: cycleId)]);

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        (await LoadEmailLogsAsync()).ShouldHaveSingleItem();
    }

    // Given an active policy and an attendee whose interval has elapsed
    // When the stable hourly evaluator runs
    // Then one new reconfirmation email is claimed for that attendee
    [TestMethod]
    public async ValueTask Execute_MinEmailIntervalElapsedSinceLastEmail_AttendeeIncluded()
    {
        var eventId = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        var attendeeId = Guid.NewGuid();
        var cycleId = Guid.NewGuid();
        await SeedPolicyAsync(eventId, now);
        await Environment.EmailDatabase.SeedAsync(db =>
            db.EmailLog.Add(ReconfirmEmailLog(eventId, attendeeId, "alice@example.com", now.AddHours(-72),
                registrationCycleId: cycleId)));
        var facade = FacadeReturning(eventId, [RegistrationItem(attendeeId, "alice@example.com", now.AddHours(-100), cycleId: cycleId)]);

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        var logs = await LoadEmailLogsAsync();
        logs.Count.ShouldBe(2);
        logs.Count(log => log.Status == EmailLogStatus.Sent).ShouldBe(2);
    }

    // Given archived, cleared, partial, future, and closed projected policies
    // When the hourly evaluator runs
    // Then only the closed policy receives its terminal evaluation
    [TestMethod]
    public async ValueTask Execute_NonEligibleProjectedPolicies_EvaluatesOnlyClosedPolicy()
    {
        var now = DateTimeOffset.UtcNow;
        var archived = TicketedEventId.New();
        var cleared = TicketedEventId.New();
        var partial = TicketedEventId.New();
        var future = TicketedEventId.New();
        var closed = TicketedEventId.New();
        await SeedPolicyAsync(archived, now, archived: true);
        await SeedPolicyAsync(cleared, now, withoutPolicy: true);
        await SeedPolicyAsync(partial, now, withoutEventContext: true);
        await SeedPolicyAsync(future, now, opensAt: now.AddHours(1), closesAt: now.AddHours(2));
        await SeedPolicyAsync(closed, now, opensAt: now.AddHours(-2), closesAt: now);
        var facade = Substitute.For<IRegistrationsFacade>();

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        (await LoadEmailLogsAsync()).ShouldBeEmpty();
        await facade.Received(1).GetRegistrationsAsync(
            TeamId.Value,
            closed.Value,
            Arg.Any<QueryRegistrationsDto>(),
            Arg.Any<CancellationToken>());
    }

    // Given one policy opening now and another closing now
    // When the hourly evaluator runs at the boundary
    // Then the open policy creates a reminder and the closing policy creates none
    [TestMethod]
    public async ValueTask Execute_WindowBoundaries_UsesOpenInclusiveCloseExclusive()
    {
        var now = DateTimeOffset.UtcNow;
        var opensNow = TicketedEventId.New();
        var closesNow = TicketedEventId.New();
        await SeedPolicyAsync(opensNow, now, opensAt: now, closesAt: now.AddHours(1));
        await SeedPolicyAsync(closesNow, now, opensAt: now.AddHours(-1), closesAt: now);
        var facade = Substitute.For<IRegistrationsFacade>();
        facade.GetRegistrationsAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<QueryRegistrationsDto>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RegistrationListItemDto>>([
                RegistrationItem(Guid.NewGuid(), "alice@example.com", now.AddDays(-2))]));
        facade.GetReconfirmDeliveryStateAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ReconfirmDeliveryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ReconfirmDeliveryState.Allowed(
                now.AddDays(-2), TimeSpan.FromHours(1), null, now.AddHours(1), now.AddHours(1), "UTC", [], []));

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        (await LoadEmailLogsAsync()).Count.ShouldBe(1);
        await facade.Received(1).GetRegistrationsAsync(
            TeamId.Value,
            opensNow.Value,
            Arg.Any<QueryRegistrationsDto>(),
            Arg.Any<CancellationToken>());
    }

    // Given an active policy with an invalid projected timezone
    // When the hourly evaluator runs
    // Then the event is skipped rather than evaluated outside quiet hours
    [TestMethod]
    public async ValueTask Execute_InvalidProjectedTimezone_SkipsEvent()
    {
        var eventId = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        await SeedPolicyAsync(eventId, now, timeZone: "Not/AReal_Zone");
        var facade = FacadeReturning(eventId, [RegistrationItem(Guid.NewGuid(), "alice@example.com", now.AddDays(-2))]);

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        (await LoadEmailLogsAsync()).ShouldBeEmpty();
        await facade.DidNotReceiveWithAnyArgs().GetRegistrationsAsync(default, default, default!, default);
    }

    // Given a maxed-out attendee and sent reconfirmation emails before the interval
    // When the hourly evaluator runs
    // Then it publishes automatic expiry without creating another reminder
    [TestMethod]
    public async ValueTask Execute_MaxReconfirmationEmailsReached_PublishesAutoExpiry()
    {
        var eventId = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        var registrationId = Guid.NewGuid();
        var cycleId = Guid.NewGuid();
        await SeedPolicyAsync(eventId, now);
        await Environment.EmailDatabase.SeedAsync(db =>
        {
            db.EmailLog.Add(ReconfirmEmailLog(eventId, registrationId, "alice@example.com", now.AddDays(-4),
                registrationCycleId: cycleId));
            db.EmailLog.Add(ReconfirmEmailLog(eventId, registrationId, "alice@example.com", now.AddDays(-3),
                registrationCycleId: cycleId));
        });
        var facade = FacadeReturning(eventId, [RegistrationItem(
            registrationId, "alice@example.com", now.AddDays(-10), effectiveMaxReconfirmationEmails: 2,
            cycleId: cycleId)]);
        var logger = new RecordingLogger<SendReconfirmationEmailsJob>();

        await BuildJob(facade, new FakeTimeProvider(now), logger: logger).Execute(JobContext());

        (await LoadEmailLogsAsync()).Count.ShouldBe(2);
        var outbox = await LoadOutboxMessagesAsync();
        outbox.Count.ShouldBe(1);
        GetRegistrationIds(outbox[0].Payload).ShouldBe([registrationId], ignoreOrder: true);
        outbox[0].Payload.RootElement.GetProperty("registrationReferences")[0]
            .GetProperty("registrationCycleId").GetGuid().ShouldBe(cycleId);
        CompletionLog(logger).Properties["RegistrationsAutoExpired"].ShouldBe(1);
    }

    // Given an attendee with a delivered reconfirmation email at the maximum
    // When the hourly evaluator runs
    // Then it publishes automatic expiry without creating another reminder
    [TestMethod]
    public async ValueTask Execute_DeliveredReconfirmationEmailReachesMaximum_PublishesAutoExpiry()
    {
        var eventId = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        var registrationId = Guid.NewGuid();
        var cycleId = Guid.NewGuid();
        await SeedPolicyAsync(eventId, now);
        await Environment.EmailDatabase.SeedAsync(db =>
            db.EmailLog.Add(ReconfirmEmailLog(
                eventId,
                registrationId,
                "alice@example.com",
                now.AddDays(-1),
                registrationCycleId: cycleId,
                status: EmailLogStatus.Delivered)));
        var facade = FacadeReturning(eventId, [RegistrationItem(
            registrationId,
            "alice@example.com",
            now.AddDays(-2),
            effectiveMaxReconfirmationEmails: 1,
            cycleId: cycleId)]);

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        (await LoadEmailLogsAsync()).ShouldHaveSingleItem();
        (await LoadOutboxMessagesAsync()).ShouldHaveSingleItem();
    }

    // Given a maxed attendee and another attendee due for a reminder
    // When email setup fails after auto-expiry is enqueued
    // Then the auto-expiry request remains committed
    [TestMethod]
    public async ValueTask Execute_EmailSetupFails_AutoExpiryIsCommittedBeforeDeliveryPreparation()
    {
        var eventId = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        var maxedRegistrationId = Guid.NewGuid();
        var maxedCycleId = Guid.NewGuid();
        var dueRegistrationId = Guid.NewGuid();
        var dueCycleId = Guid.NewGuid();
        await SeedPolicyAsync(eventId, now);
        await Environment.EmailDatabase.SeedAsync(db =>
        {
            db.EmailLog.Add(ReconfirmEmailLog(
                eventId, maxedRegistrationId, "maxed@example.com", now.AddDays(-2), maxedCycleId));
            db.EmailLog.Add(ReconfirmEmailLog(
                eventId, dueRegistrationId, "due@example.com", now.AddDays(-2), dueCycleId));
        });
        var facade = FacadeReturning(eventId,
        [
            RegistrationItem(maxedRegistrationId, "maxed@example.com", now.AddDays(-10), 1, maxedCycleId),
            RegistrationItem(dueRegistrationId, "due@example.com", now.AddDays(-10), 2, dueCycleId)
        ]);

        await BuildJob(facade, new FakeTimeProvider(now), invalidSettings: true).Execute(JobContext());

        var outbox = await LoadOutboxMessagesAsync();
        outbox.ShouldHaveSingleItem();
        GetRegistrationIds(outbox[0].Payload).ShouldBe([maxedRegistrationId]);
        (await LoadEmailLogsAsync()).Count.ShouldBe(2);
    }

    // Given an active policy closing now with maxed and below-max attendees during quiet hours
    // When the hourly evaluator reaches the exclusive close boundary
    // Then it cancels only the maxed attendee without creating a reminder job
    [TestMethod]
    public async ValueTask Execute_AtPolicyClose_CancelsOnlyMaxedAttendeesWithoutReminder()
    {
        var now = new DateTimeOffset(2030, 6, 1, 23, 0, 0, TimeSpan.Zero);
        var fixture = ReconfirmPolicyCloseFixture.MaxedAndBelowMaximum(now);
        await fixture.SetupAsync(Environment);

        await BuildJob(fixture.Facade(), new FakeTimeProvider(now)).Execute(JobContext());

        (await LoadEmailLogsAsync()).Count.ShouldBe(2);
        var outbox = await LoadOutboxMessagesAsync();
        outbox.ShouldHaveSingleItem();
        GetRegistrationIds(outbox[0].Payload).ShouldBe([fixture.MaxedRegistrationId]);
    }

    // Given an active policy that has already reached its close boundary
    // When the hourly evaluator runs again for the same policy close
    // Then it does not publish a second automatic expiry event
    [TestMethod]
    public async ValueTask Execute_AtPolicyClose_RedeliveryIsIdempotent()
    {
        var now = DateTimeOffset.UtcNow;
        var fixture = ReconfirmPolicyCloseFixture.SingleMaxed(now);
        await fixture.SetupAsync(Environment);
        var job = BuildJob(fixture.Facade(), new FakeTimeProvider(now));

        await job.Execute(JobContext());
        await job.Execute(JobContext());

        (await LoadEmailLogsAsync()).ShouldHaveSingleItem();
        (await LoadOutboxMessagesAsync()).ShouldHaveSingleItem();
    }

    // Given an unreconfirmed attendee at their reminder maximum with a 48-hour response period
    // When the policy closes before, exactly at, or after the response period ends
    // Then automatic expiry is requested only when the full response period elapsed before close
    [TestMethod]
    [DataRow(172799, false)]
    [DataRow(172800, true)]
    [DataRow(172801, true)]
    public async ValueTask Execute_AtPolicyClose_RespectsFinalResponsePeriod(int lastEmailAgeSeconds, bool expires)
    {
        var now = new DateTimeOffset(2030, 6, 1, 18, 0, 0, TimeSpan.Zero);
        var fixture = ReconfirmPolicyCloseFixture.SingleMaxed(now, TimeSpan.FromSeconds(lastEmailAgeSeconds));
        await fixture.SetupAsync(Environment);

        await BuildJob(fixture.Facade(), new FakeTimeProvider(now)).Execute(JobContext());

        (await LoadEmailLogsAsync()).ShouldHaveSingleItem();
        var outbox = await LoadOutboxMessagesAsync();
        outbox.Count.ShouldBe(expires ? 1 : 0);
        if (expires)
            GetRegistrationIds(outbox[0].Payload).ShouldBe([fixture.MaxedRegistrationId]);
    }

    // Given a maxed attendee whose final response period had not elapsed when the policy closed
    // When the first closing evaluation is delayed until after that response period
    // Then the registration is preserved and later ticks never request its expiry
    [TestMethod]
    public async ValueTask Execute_DelayedPolicyClose_PreservesAttendeeWhoseResponsePeriodWasIncompleteAtClose()
    {
        var closesAt = new DateTimeOffset(2030, 6, 1, 18, 0, 0, TimeSpan.Zero);
        var fixture = ReconfirmPolicyCloseFixture.SingleMaxed(closesAt, TimeSpan.FromHours(8));
        await fixture.SetupAsync(Environment);
        var clock = new FakeTimeProvider(closesAt.AddDays(3));
        var job = BuildJob(fixture.Facade(), clock);

        await job.Execute(JobContext());
        clock.Advance(TimeSpan.FromHours(1));
        await job.Execute(JobContext());

        (await LoadOutboxMessagesAsync()).ShouldBeEmpty();
        (await LoadEmailLogsAsync()).ShouldHaveSingleItem();
    }

    // Given a registered attendee with only failed and pending reconfirmation logs
    // When the hourly evaluator runs
    // Then the attendee remains eligible because only sent emails count
    [TestMethod]
    public async ValueTask Execute_OnlyUnsentReconfirmationLogs_StillClaimsEmail()
    {
        var eventId = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        var registrationId = Guid.NewGuid();
        await SeedPolicyAsync(eventId, now);
        await Environment.EmailDatabase.SeedAsync(db =>
        {
            db.EmailLog.Add(UnsentReconfirmEmailLog(
                eventId, registrationId, "alice@example.com", EmailLogStatus.Failed, now.AddDays(-2)));
            db.EmailLog.Add(UnsentReconfirmEmailLog(
                eventId, registrationId, "alice@example.com", EmailLogStatus.Pending, now.AddDays(-1)));
        });
        var facade = FacadeReturning(eventId, [RegistrationItem(
            registrationId, "alice@example.com", now.AddDays(-10), effectiveMaxReconfirmationEmails: 1,
            cycleId: Guid.NewGuid())]);

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        var logs = await LoadEmailLogsAsync();
        logs.Count.ShouldBe(3);
        (await LoadOutboxMessagesAsync()).ShouldBeEmpty();
    }

    // Given a registration reset after a previous cycle had sent reconfirmation emails
    // When the hourly evaluator runs for the fresh cycle
    // Then prior-cycle emails do not exhaust the maximum
    [TestMethod]
    public async ValueTask Execute_ReconfirmationLogsBeforeRegistrationCycle_AreIgnored()
    {
        var eventId = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        var registrationId = Guid.NewGuid();
        await SeedPolicyAsync(eventId, now);
        await Environment.EmailDatabase.SeedAsync(db =>
        {
            db.EmailLog.Add(ReconfirmEmailLog(
                eventId, registrationId, "alice@example.com", now.AddDays(-10)));
        });
        var facade = FacadeReturning(eventId, [RegistrationItem(
            registrationId, "alice@example.com", now.AddDays(-2), effectiveMaxReconfirmationEmails: 1,
            cycleId: Guid.NewGuid())]);

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        var logs = await LoadEmailLogsAsync();
        logs.Count.ShouldBe(2);
        (await LoadOutboxMessagesAsync()).ShouldBeEmpty();
    }

    // Given a sent reconfirmation email from a different cycle inside the fresh cycle's dates
    // When the hourly evaluator runs
    // Then the mismatched-cycle email does not exhaust the current maximum
    [TestMethod]
    public async ValueTask Execute_ReconfirmationLogFromDifferentCycle_IsIgnored()
    {
        var eventId = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        var registrationId = Guid.NewGuid();
        var currentCycleId = Guid.NewGuid();
        await SeedPolicyAsync(eventId, now);
        await Environment.EmailDatabase.SeedAsync(db =>
            db.EmailLog.Add(ReconfirmEmailLog(
                eventId,
                registrationId,
                "alice@example.com",
                now.AddDays(-1),
                registrationCycleId: Guid.NewGuid())));
        var facade = FacadeReturning(eventId, [RegistrationItem(
            registrationId,
            "alice@example.com",
            now.AddDays(-2),
            effectiveMaxReconfirmationEmails: 1,
            cycleId: currentCycleId)]);

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        var logs = await LoadEmailLogsAsync();
        logs.Count.ShouldBe(2);
        (await LoadOutboxMessagesAsync()).ShouldBeEmpty();
    }

    // Given a fresh registration with a legacy null-cycle reconfirmation log
    // When the hourly evaluator runs
    // Then the unknown-cycle log does not exhaust the explicit current cycle
    [TestMethod]
    public async ValueTask Execute_NullCycleReconfirmationLog_IsIgnoredForExplicitCycle()
    {
        var eventId = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        var registrationId = Guid.NewGuid();
        var cycleId = Guid.NewGuid();
        await SeedPolicyAsync(eventId, now);
        await Environment.EmailDatabase.SeedAsync(db =>
            db.EmailLog.Add(ReconfirmEmailLog(
                eventId,
                registrationId,
                "alice@example.com",
                now.AddHours(-2),
                status: EmailLogStatus.Sent)));
        var facade = FacadeReturning(eventId, [RegistrationItem(
            registrationId,
            "alice@example.com",
            now.AddDays(-2),
            effectiveMaxReconfirmationEmails: 1,
            cycleId: cycleId)]);

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        var logs = await LoadEmailLogsAsync();
        logs.Count.ShouldBe(2);
        (await LoadOutboxMessagesAsync()).ShouldBeEmpty();
    }

    // Given an active policy with overnight quiet hours
    // When the hourly evaluation runs during the local quiet interval
    // Then no reconfirmation email is claimed
    [TestMethod]
    public async ValueTask Execute_DuringOvernightQuietHours_SkipsEvent()
    {
        var eventId = TicketedEventId.New();
        var now = new DateTimeOffset(2030, 6, 1, 23, 0, 0, TimeSpan.Zero);
        await SeedPolicyAsync(eventId, now, new TimeOnly(22, 0), new TimeOnly(8, 0));
        var facade = FacadeReturning(eventId, [RegistrationItem(Guid.NewGuid(), "alice@example.com", now.AddDays(-2))]);

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        (await LoadEmailLogsAsync()).ShouldBeEmpty();
        await facade.DidNotReceiveWithAnyArgs().GetRegistrationsAsync(default, default, default!, default);
    }

    // Given active policies for two events
    // When the single hourly evaluation runs
    // Then each eligible event is committed independently
    [TestMethod]
    public async ValueTask Execute_MultipleActivePolicies_DeliversOneEmailPerEligibleEvent()
    {
        var firstEvent = TicketedEventId.New();
        var secondEvent = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        await SeedPolicyAsync(firstEvent, now);
        await SeedPolicyAsync(secondEvent, now);
        var facade = Substitute.For<IRegistrationsFacade>();
        facade.GetRegistrationsAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<QueryRegistrationsDto>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyList<RegistrationListItemDto>>([
                RegistrationItem(Guid.NewGuid(), $"{call.ArgAt<Guid>(1)}@example.com", now.AddDays(-2))]));
        facade.GetReconfirmDeliveryStateAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ReconfirmDeliveryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ReconfirmDeliveryState.Allowed(
                now.AddDays(-2), TimeSpan.FromHours(1), null, now.AddHours(1), now.AddHours(1), "UTC", [], []));

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        (await LoadEmailLogsAsync()).Count.ShouldBe(2);
        _lastSender.SessionsOpened.ShouldBe(1);
        _lastSender.SessionsClosed.ShouldBe(1);
        _lastSender.SentMessages.Count.ShouldBe(2);
        (await Environment.EmailDatabase.Context.EmailLog.AsNoTracking().CountAsync())
            .ShouldBe(2);
    }

    // Given one evaluated event with multiple eligible attendees
    // When the hourly evaluator sends reconfirmations
    // Then all messages are sent using one event composition scope
    [TestMethod]
    public async ValueTask Execute_MultipleCandidates_ReusesOneEventCompositionScope()
    {
        var now = DateTimeOffset.UtcNow;
        var eventId = TicketedEventId.New();
        await SeedPolicyAsync(eventId, now);
        var candidates = new[]
        {
            RegistrationItem(Guid.NewGuid(), "alice@example.com", now.AddDays(-2)),
            RegistrationItem(Guid.NewGuid(), "bob@example.com", now.AddDays(-2))
        };
        var facade = FacadeReturning(eventId, candidates);

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        _lastSender.SentMessages.Count.ShouldBe(2);
        _eventCompositionScopeCreations.ShouldBe(1);
        _eventCompositionScopeCreations.ShouldBe(1);
    }

    // Given two live candidates whose delivery crosses the requested deadline
    // When the hourly run sends the reminders
    // Then both candidates finish through the shared SMTP session
    [TestMethod]
    public async ValueTask Execute_DeliveryCrossesRequestedDeadline_DeliversAllCandidates()
    {
        var start = new DateTimeOffset(2030, 6, 1, 21, 59, 0, TimeSpan.Zero);
        var close = start.AddMinutes(1);
        var eventId = TicketedEventId.New();
        await SeedPolicyAsync(
            eventId,
            start,
            opensAt: start.AddDays(-1),
            closesAt: close);
        var fakeTime = new FakeTimeProvider(start);
        var first = RegistrationItem(Guid.NewGuid(), "alice@example.com", start.AddDays(-2));
        var second = RegistrationItem(Guid.NewGuid(), "bob@example.com", start.AddDays(-2));
        var facade = FacadeReturning(eventId, [first, second]);
        facade.GetReconfirmDeliveryStateAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ReconfirmDeliveryQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.Arg<ReconfirmDeliveryQuery>()!;
                return query.Now >= close
                    ? new ReconfirmDeliveryState.Suppressed(ReconfirmDeliverySuppression.OutsideWindow)
                    : new ReconfirmDeliveryState.Allowed(
                        start.AddDays(-2), TimeSpan.FromHours(1), null, close, close, "UTC", [], []);
            });

        var job = BuildJob(facade, fakeTime);
        _lastSender.OnBeforeSendAsync = message =>
        {
            if (message.RecipientAddress == "alice@example.com")
                fakeTime.Advance(TimeSpan.FromMinutes(2));
            return Task.CompletedTask;
        };

        await job.Execute(JobContext());

        var logs = await LoadEmailLogsAsync();
        logs.Count.ShouldBe(2);
        logs.ShouldAllBe(log => log.Status == EmailLogStatus.Sent);
        _lastSender.SessionsOpened.ShouldBe(1);
        _lastSender.SentMessages.Count.ShouldBe(2);
    }

    // Given a later policy that reaches its requested deadline while an earlier policy sends
    // When the hourly job evaluates policies in sequence
    // Then the later policy performs terminal evaluation instead of starting delivery
    [TestMethod]
    public async ValueTask Execute_LaterPolicyCrossesDeadlineDuringEarlierDelivery_UsesFreshPolicyTime()
    {
        var start = new DateTimeOffset(2030, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var firstEvent = TicketedEventId.New();
        var laterEvent = TicketedEventId.New();
        await SeedPolicyAsync(
            firstEvent,
            start,
            opensAt: start.AddHours(-1),
            closesAt: start.AddHours(1));
        await SeedPolicyAsync(
            laterEvent,
            start.AddTicks(1),
            opensAt: start.AddHours(-1),
            closesAt: start.AddSeconds(30));

        var firstCandidate = RegistrationItem(Guid.NewGuid(), "first@example.com", start.AddDays(-2));
        var laterCandidate = RegistrationItem(Guid.NewGuid(), "later@example.com", start.AddDays(-2));
        var facade = Substitute.For<IRegistrationsFacade>();
        facade.GetRegistrationsAsync(
                TeamId.Value,
                firstEvent.Value,
                Arg.Any<QueryRegistrationsDto>(),
                Arg.Any<CancellationToken>())
            .Returns([firstCandidate]);
        facade.GetRegistrationsAsync(
                TeamId.Value,
                laterEvent.Value,
                Arg.Any<QueryRegistrationsDto>(),
                Arg.Any<CancellationToken>())
            .Returns([laterCandidate]);
        facade.GetReconfirmDeliveryStateAsync(
                TeamId.Value,
                firstEvent.Value,
                Arg.Any<ReconfirmDeliveryQuery>(),
                Arg.Any<CancellationToken>())
            .Returns(new ReconfirmDeliveryState.Allowed(
                firstCandidate.CreatedAt, TimeSpan.FromHours(1), null, start.AddHours(1), start.AddHours(1), "UTC", [], []));

        var fakeTime = new FakeTimeProvider(start);
        var job = BuildJob(facade, fakeTime);
        _lastSender.OnBeforeSendAsync = message =>
        {
            if (message.RecipientAddress == firstCandidate.Email)
                fakeTime.Advance(TimeSpan.FromMinutes(1));
            return Task.CompletedTask;
        };

        await job.Execute(JobContext());

        var logs = await LoadEmailLogsAsync();
        logs.ShouldHaveSingleItem().TicketedEventId.ShouldBe(firstEvent);
        (await Environment.EmailDatabase.Context.ReconfirmPolicyCloseEvaluations.AsNoTracking()
                .CountAsync(e => e.TicketedEventId == laterEvent))
            .ShouldBe(1);
    }

    // Given candidate selection that advances into event quiet hours
    // When the hourly job reaches the delivery gate
    // Then it skips claiming a reminder
    [TestMethod]
    public async ValueTask Execute_CandidateSelectionEntersQuietHours_SkipsDelivery()
    {
        var start = new DateTimeOffset(2030, 6, 1, 21, 59, 0, TimeSpan.Zero);
        var eventId = TicketedEventId.New();
        await SeedPolicyAsync(
            eventId,
            start,
            quietStart: new TimeOnly(22, 0),
            quietEnd: new TimeOnly(23, 0),
            opensAt: start.AddHours(-1),
            closesAt: start.AddHours(1));
        var fakeTime = new FakeTimeProvider(start);
        var candidate = RegistrationItem(Guid.NewGuid(), "quiet@example.com", start.AddDays(-2));
        var facade = FacadeReturning(eventId, [candidate]);
        facade.GetRegistrationsAsync(
                TeamId.Value,
                eventId.Value,
                Arg.Any<QueryRegistrationsDto>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                fakeTime.Advance(TimeSpan.FromMinutes(2));
                return Task.FromResult<IReadOnlyList<RegistrationListItemDto>>([candidate]);
            });

        await BuildJob(facade, fakeTime).Execute(JobContext());

        (await LoadEmailLogsAsync()).ShouldBeEmpty();
    }

    // Given candidate selection that advances beyond the requested deadline
    // When the hourly job reaches the delivery gate
    // Then it performs terminal evaluation without claiming a reminder
    [TestMethod]
    public async ValueTask Execute_CandidateSelectionCrossesDeadline_PerformsTerminalEvaluation()
    {
        var start = new DateTimeOffset(2030, 6, 1, 21, 59, 0, TimeSpan.Zero);
        var eventId = TicketedEventId.New();
        await SeedPolicyAsync(
            eventId,
            start,
            opensAt: start.AddHours(-1),
            closesAt: start.AddMinutes(1));
        var fakeTime = new FakeTimeProvider(start);
        var candidate = RegistrationItem(Guid.NewGuid(), "deadline@example.com", start.AddDays(-2));
        var facade = FacadeReturning(eventId, [candidate]);
        facade.GetRegistrationsAsync(
                TeamId.Value,
                eventId.Value,
                Arg.Any<QueryRegistrationsDto>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                fakeTime.Advance(TimeSpan.FromMinutes(2));
                return Task.FromResult<IReadOnlyList<RegistrationListItemDto>>([candidate]);
            });

        await BuildJob(facade, fakeTime).Execute(JobContext());

        (await LoadEmailLogsAsync()).ShouldBeEmpty();
        (await Environment.EmailDatabase.Context.ReconfirmPolicyCloseEvaluations.AsNoTracking()
                .CountAsync(e => e.TicketedEventId == eventId))
            .ShouldBe(1);
    }

    // Given a live candidate whose state changes after its EmailLog claim
    // When admission is checked immediately before SMTP
    // Then the reminder is suppressed without a delivered message
    [TestMethod]
    public async ValueTask Execute_CandidateReconfirmedAfterClaim_SuppressesBeforeSmtp()
    {
        var now = DateTimeOffset.UtcNow;
        var eventId = TicketedEventId.New();
        await SeedPolicyAsync(eventId, now);
        var candidate = RegistrationItem(Guid.NewGuid(), "alice@example.com", now.AddDays(-2));
        var facade = FacadeReturning(eventId, [candidate]);
        var admissionCalls = 0;
        facade.GetReconfirmDeliveryStateAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ReconfirmDeliveryQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++admissionCalls == 1
                ? new ReconfirmDeliveryState.Allowed(candidate.CreatedAt, TimeSpan.FromHours(1), null, now.AddHours(1), now.AddHours(1), "UTC", [], [])
                : new ReconfirmDeliveryState.Suppressed(ReconfirmDeliverySuppression.RegistrationReconfirmed));

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        _lastSender.SentMessages.ShouldBeEmpty();
        (await Environment.EmailDatabase.Context.EmailLog.AsNoTracking().ToListAsync()).ShouldBeEmpty();
    }

    // Given a candidate whose authoritative state changes after its EmailLog claim
    // When admission is checked before each SMTP attempt
    // Then cancelled, cycled, reticketed, archived, or disabled candidates are suppressed
    [TestMethod]
    [DataRow(nameof(ReconfirmDeliverySuppression.RegistrationCancelled))]
    [DataRow(nameof(ReconfirmDeliverySuppression.RegistrationCycleChanged))]
    [DataRow(nameof(ReconfirmDeliverySuppression.TicketSelectionChanged))]
    [DataRow(nameof(ReconfirmDeliverySuppression.EventNotActive))]
    [DataRow(nameof(ReconfirmDeliverySuppression.PolicyDisabled))]
    public async ValueTask Execute_AuthoritativeStateChangesAfterClaim_SuppressesBeforeSmtp(string reason)
    {
        var now = DateTimeOffset.UtcNow;
        var eventId = TicketedEventId.New();
        await SeedPolicyAsync(eventId, now);
        var candidate = RegistrationItem(Guid.NewGuid(), "alice@example.com", now.AddDays(-2));
        var facade = FacadeReturning(eventId, [candidate]);
        var admissionCalls = 0;
        facade.GetReconfirmDeliveryStateAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ReconfirmDeliveryQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++admissionCalls == 1
                ? new ReconfirmDeliveryState.Allowed(candidate.CreatedAt, TimeSpan.FromHours(1), null, now.AddHours(1), now.AddHours(1), "UTC", [], [])
                : new ReconfirmDeliveryState.Suppressed(
                    Enum.Parse<ReconfirmDeliverySuppression>(reason)));

        await BuildJob(facade, new FakeTimeProvider(now)).Execute(JobContext());

        _lastSender.SentMessages.ShouldBeEmpty();
        (await Environment.EmailDatabase.Context.EmailLog.AsNoTracking().ToListAsync()).ShouldBeEmpty();
    }

    // Given two candidates and an SMTP failure for one of them
    // When the hourly reminders are delivered
    // Then successful and failed EmailLog outcomes are both recorded
    [TestMethod]
    public async ValueTask Execute_MixedSmtpResults_CompletesAndAuditsEachAttempt()
    {
        var now = DateTimeOffset.UtcNow;
        var eventId = TicketedEventId.New();
        await SeedPolicyAsync(eventId, now);
        var failedRegistrationId = Guid.NewGuid();
        var candidates = new[]
        {
            RegistrationItem(Guid.NewGuid(), "alice@example.com", now.AddDays(-2)),
            RegistrationItem(failedRegistrationId, "bob@example.com", now.AddDays(-2))
        };
        var facade = FacadeReturning(eventId, candidates);
        facade.GetReconfirmDeliveryStateAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ReconfirmDeliveryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ReconfirmDeliveryState.Allowed(now.AddDays(-2), TimeSpan.FromHours(1), null, now.AddHours(1), now.AddHours(1), "UTC", [], []));

        var logger = new RecordingLogger<SendReconfirmationEmailsJob>();
        var job = BuildJob(facade, new FakeTimeProvider(now), logger: logger);
        _lastSender.FailOn("bob@example.com");
        await job.Execute(JobContext());

        var logs = await Environment.EmailDatabase.Context.EmailLog.AsNoTracking().ToListAsync();
        logs.Count.ShouldBe(2);
        logs.Count(log => log.Status == EmailLogStatus.Sent).ShouldBe(1);
        logs.Count(log => log.Status == EmailLogStatus.Failed).ShouldBe(1);
        var error = logger.Entries.Single(entry => entry.Level == LogLevel.Error);
        error.Message.ShouldContain(failedRegistrationId.ToString());
        error.Message.ShouldNotContain("bob@example.com");
        CompletionLog(logger).Properties["Failures"].ShouldBe(1);
    }

    // Given a previous hourly delivery whose SMTP attempt failed
    // When a later hourly run evaluates the same live candidate
    // Then the failed attempt does not consume the successful-email allowance
    [TestMethod]
    public async ValueTask Execute_FailedAttempt_DoesNotBlockFutureReminder()
    {
        var firstNow = DateTimeOffset.UtcNow;
        var eventId = TicketedEventId.New();
        await SeedPolicyAsync(eventId, firstNow, closesAt: firstNow.AddDays(1));
        var candidate = RegistrationItem(Guid.NewGuid(), "alice@example.com", firstNow.AddDays(-2));
        var facade = FacadeReturning(eventId, [candidate]);
        facade.GetReconfirmDeliveryStateAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ReconfirmDeliveryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ReconfirmDeliveryState.Allowed(candidate.CreatedAt, TimeSpan.FromHours(1), 1, firstNow.AddHours(1), firstNow.AddDays(1), "UTC", [], []));

        var firstJob = BuildJob(facade, new FakeTimeProvider(firstNow));
        _lastSender.FailOn("alice@example.com");
        await firstJob.Execute(JobContext());

        var secondNow = firstNow.AddHours(2);
        await BuildJob(facade, new FakeTimeProvider(secondNow)).Execute(JobContext());

        var logs = await Environment.EmailDatabase.Context.EmailLog.AsNoTracking().ToListAsync();
        logs.Count.ShouldBe(2);
        logs.Select(log => log.IdempotencyKey).Distinct().Count().ShouldBe(2);
        logs.Count(log => log.Status == EmailLogStatus.Failed).ShouldBe(1);
        logs.Count(log => log.Status == EmailLogStatus.Sent).ShouldBe(1);
    }

    // Given a previously persisted pending reconfirmation claim
    // When a later job execution starts and evaluates the due candidate
    // Then it fails the orphaned claim and creates a fresh delivery claim
    [TestMethod]
    public async ValueTask Execute_PreviousPendingClaim_IsFailedBeforeFreshDeliveryClaim()
    {
        var now = DateTimeOffset.UtcNow;
        var eventId = TicketedEventId.New();
        await SeedPolicyAsync(eventId, now);
        var registrationId = Guid.NewGuid();
        var cycleId = Guid.NewGuid();
        var candidate = RegistrationItem(registrationId, "alice@example.com", now.AddDays(-2), cycleId: cycleId);
        await Environment.EmailDatabase.SeedAsync(db =>
            db.EmailLog.Add(EmailLog.Create(
                TeamId,
                eventId,
                "reconfirm:pending-claim",
                EmailAddress.From(candidate.Email),
                BuiltInEmailTemplateNames.Reconfirmation,
                "Please reconfirm",
                EmailLogStatus.Pending,
                null,
                now.AddDays(-30),
                registrationId: RegistrationId.From(registrationId),
                registrationCycleId: RegistrationCycleId.From(cycleId))));
        var facade = FacadeReturning(eventId, [candidate]);
        facade.GetReconfirmDeliveryStateAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ReconfirmDeliveryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ReconfirmDeliveryState.Allowed(candidate.CreatedAt, TimeSpan.FromHours(1), null, now.AddHours(1), now.AddHours(1), "UTC", [], []));

        var logger = new RecordingLogger<SendReconfirmationEmailsJob>();
        await BuildJob(facade, new FakeTimeProvider(now), logger: logger).Execute(JobContext());

        var logs = await LoadEmailLogsAsync();
        logs.Count.ShouldBe(2);
        logs.Count(log => log.Status == EmailLogStatus.Failed).ShouldBe(1);
        logs.Single(log => log.Status == EmailLogStatus.Failed)
            .LastError!.ShouldContain("interrupted");
        logs.Count(log => log.Status == EmailLogStatus.Sent).ShouldBe(1);
        logs.Select(log => log.IdempotencyKey).Distinct().Count().ShouldBe(2);
        logs.ShouldAllBe(log => log.RegistrationCycleId == RegistrationCycleId.From(cycleId));
        _lastSender.SentMessages.ShouldHaveSingleItem();
        logger.Entries.ShouldContain(entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("orphaned", StringComparison.Ordinal));
        CompletionLog(logger).Properties["OrphanedClaimsFailed"].ShouldBe(1);
    }

    // Given a worker cancellation that interrupts SMTP delivery
    // When the hourly job executes with the cancellation token
    // Then it records the interrupted email as Failed before propagating cancellation
    [TestMethod]
    public async ValueTask Execute_CancellationInterruptsDelivery_PersistsFailedEmailLog()
    {
        var now = DateTimeOffset.UtcNow;
        var eventId = TicketedEventId.New();
        await SeedPolicyAsync(eventId, now);
        var candidate = RegistrationItem(Guid.NewGuid(), "cancelled-worker@example.com", now.AddDays(-2));
        var facade = FacadeReturning(eventId, [candidate]);
        facade.GetReconfirmDeliveryStateAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ReconfirmDeliveryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ReconfirmDeliveryState.Allowed(candidate.CreatedAt, TimeSpan.FromHours(1), null, now.AddHours(1), now.AddHours(1), "UTC", [], []));
        using var cancellation = new CancellationTokenSource();
        var job = BuildJob(facade, new FakeTimeProvider(now));
        _lastSender.OnBeforeSendAsync = _ =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        };

        await Should.ThrowAsync<OperationCanceledException>(
            () => job.Execute(JobContext(cancellation.Token)));

        (await LoadEmailLogsAsync()).ShouldHaveSingleItem().Status.ShouldBe(EmailLogStatus.Failed);
    }

    // Given one active event with one eligible attendee
    // When the reconfirmation run completes
    // Then its structured completion log contains PII-free run counts
    [TestMethod]
    public async ValueTask Execute_CompletedRun_LogsStructuredPiiFreeCounts()
    {
        var eventId = TicketedEventId.New();
        var now = DateTimeOffset.UtcNow;
        await SeedPolicyAsync(eventId, now);
        var logger = new RecordingLogger<SendReconfirmationEmailsJob>();
        var facade = FacadeReturning(eventId, [RegistrationItem(
            Guid.NewGuid(), "alice@example.com", now.AddDays(-2))]);

        await BuildJob(facade, new FakeTimeProvider(now), logger: logger).Execute(JobContext());

        var start = logger.Entries.Single(entry => entry.Message.StartsWith(
            "Reconfirmation email run started", StringComparison.Ordinal));
        start.Level.ShouldBe(LogLevel.Information);
        start.Properties["RunStartedAt"].ShouldBe(now);

        var completion = CompletionLog(logger);
        completion.Level.ShouldBe(LogLevel.Information);
        completion.Properties["Duration"].ShouldBeOfType<TimeSpan>().ShouldBeGreaterThanOrEqualTo(TimeSpan.Zero);
        completion.Properties["PoliciesFound"].ShouldBe(1);
        completion.Properties["EventsEvaluated"].ShouldBe(1);
        completion.Properties["EmailsSent"].ShouldBe(1);
        completion.Properties["CandidatesDeferred"].ShouldBe(0);
        completion.Properties["DeliveriesSkipped"].ShouldBe(0);
        completion.Properties["OrphanedClaimsFailed"].ShouldBe(0);
        completion.Properties["RegistrationsAutoExpired"].ShouldBe(0);
        completion.Properties["Failures"].ShouldBe(0);
        logger.Entries.Select(entry => entry.Message).ShouldNotContain(
            message => message.Contains("alice@example.com", StringComparison.Ordinal));
    }

    // Given a candidate rejected by authoritative reconfirmation admission
    // When the reconfirmation run evaluates the candidate
    // Then the warning contains its registration identifier and safe reason
    [TestMethod]
    public async ValueTask Execute_AdmissionSuppression_LogsRegistrationAndReason()
    {
        var now = DateTimeOffset.UtcNow;
        var eventId = TicketedEventId.New();
        var registrationId = Guid.NewGuid();
        await SeedPolicyAsync(eventId, now);
        var candidate = RegistrationItem(registrationId, "alice@example.com", now.AddDays(-2));
        var facade = FacadeReturning(eventId, [candidate]);
        facade.GetReconfirmDeliveryStateAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ReconfirmDeliveryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ReconfirmDeliveryState.Suppressed(ReconfirmDeliverySuppression.RegistrationReconfirmed));
        var logger = new RecordingLogger<SendReconfirmationEmailsJob>();

        await BuildJob(facade, new FakeTimeProvider(now), logger: logger).Execute(JobContext());

        var warning = logger.Entries.Single(entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("delivery skipped", StringComparison.Ordinal));
        warning.Message.ShouldContain(registrationId.ToString());
        warning.Message.ShouldContain(nameof(ReconfirmDeliverySuppression.RegistrationReconfirmed));
        warning.Message.ShouldNotContain("alice@example.com");
        CompletionLog(logger).Properties["DeliveriesSkipped"].ShouldBe(1);
    }

    // Given a reconfirmation interval below the supported minimum
    // When the Worker email module is configured
    // Then startup configuration fails validation
    [TestMethod]
    [DataRow("00:00:30")]
    [DataRow("00:00:00")]
    [DataRow("-00:01:00")]
    public void AddEmailModuleWorker_IntervalBelowMinimum_FailsConfiguration(string interval)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration[ReconfirmationJobOptions.IntervalConfigurationKey] = interval;

        Should.Throw<OptionsValidationException>(() => builder.AddEmailModuleWorker());
    }

    // Given a Worker configuration with a malformed reconfirmation interval
    // When the email module is configured
    // Then startup configuration fails validation
    [TestMethod]
    public void AddEmailModuleWorker_MalformedInterval_FailsConfiguration()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration[ReconfirmationJobOptions.IntervalConfigurationKey] = "not-a-duration";

        Should.Throw<OptionsValidationException>(() => builder.AddEmailModuleWorker());
    }

    // Given a Worker configuration without a reconfirmation interval
    // When the email module is configured
    // Then startup configuration fails validation
    [TestMethod]
    public void AddEmailModuleWorker_MissingInterval_FailsConfiguration()
    {
        var builder = Host.CreateApplicationBuilder();

        Should.Throw<OptionsValidationException>(() => builder.AddEmailModuleWorker());
    }

    // Given a Worker reconfirmation interval of five minutes
    // When the email module registers its Quartz schedule
    // Then the trigger uses that interval and starts immediately
    [TestMethod]
    public async ValueTask AddEmailModuleWorker_ConfiguredInterval_RegistersSimpleTrigger()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["Email:Reconfirmation:Interval"] = "00:05:00";
        builder.AddEmailModuleWorker();
        var provider = builder.Services.BuildServiceProvider();
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        var trigger = await scheduler.GetTrigger(new TriggerKey(SendReconfirmationEmailsJob.TriggerName));
        trigger.ShouldNotBeNull();
        trigger.ShouldBeAssignableTo<ISimpleTrigger>().RepeatInterval.ShouldBe(TimeSpan.FromMinutes(5));
        trigger.StartTimeUtc.ShouldBeLessThanOrEqualTo(DateTimeOffset.UtcNow);
        trigger.Key.Name.ShouldBe("RequestReconfirmationsJob.Hourly");
        trigger.JobKey.Name.ShouldBe("RequestReconfirmationsJob");
        var job = await scheduler.GetJobDetail(new JobKey(SendReconfirmationEmailsJob.Name));
        job.ShouldNotBeNull();
        job.JobType.ShouldBe(typeof(SendReconfirmationEmailsJob));
        provider.GetRequiredService<IOptions<QuartzOptions>>().Value
            .Scheduling.OverWriteExistingData.ShouldBeTrue();
    }

    // Given the Worker default reconfirmation interval
    // When the email module registers its Quartz schedule
    // Then the trigger runs hourly with the stable legacy identity
    [TestMethod]
    public async ValueTask AddEmailModuleWorker_DefaultInterval_RegistersHourlyTrigger()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration[ReconfirmationJobOptions.IntervalConfigurationKey] =
            ReconfirmationJobOptions.DefaultInterval.ToString();
        builder.AddEmailModuleWorker();
        var provider = builder.Services.BuildServiceProvider();
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        var trigger = await scheduler.GetTrigger(new TriggerKey("RequestReconfirmationsJob.Hourly"));
        trigger.ShouldNotBeNull();
        trigger.ShouldBeAssignableTo<ISimpleTrigger>().RepeatInterval.ShouldBe(TimeSpan.FromHours(1));
    }

    private async Task SeedPolicyAsync(
        TicketedEventId eventId,
        DateTimeOffset now,
        TimeOnly? quietStart = null,
        TimeOnly? quietEnd = null,
        DateTimeOffset? opensAt = null,
        DateTimeOffset? closesAt = null,
        int minEmailIntervalHours = 24,
        bool archived = false,
        bool withoutPolicy = false,
        bool withoutEventContext = false,
        string timeZone = "UTC")
    {
        var builder = new EventEmailContextViewBuilder()
            .ForTeam(TeamId)
            .ForEvent(eventId)
            .At(now)
            .WithTimeZone(timeZone)
            .WithMinEmailIntervalHours(minEmailIntervalHours)
            .WithWindow(opensAt ?? now.AddHours(-1), closesAt ?? now.AddHours(1));
        if (quietStart.HasValue && quietEnd.HasValue)
            builder.WithQuietHours(quietStart.Value, quietEnd.Value);
        if (archived)
            builder.Archived();
        if (withoutPolicy)
            builder.WithoutReconfirmPolicy();
        if (withoutEventContext)
            builder.WithoutEventContext();

        await Environment.EmailDatabase.SeedAsync(db => db.EventEmailContexts.Add(builder.Build()));
    }

    private static RegistrationListItemDto RegistrationItem(
        Guid registrationId,
        string email,
        DateTimeOffset createdAt,
        int? effectiveMaxReconfirmationEmails = null,
        Guid? cycleId = null) =>
        new(registrationId, email, "Alice", "Test", [], new Dictionary<string, string>(), createdAt,
            cycleId ?? Guid.NewGuid(), 1, 1, RegistrationStatus.Registered, false, null,
            effectiveMaxReconfirmationEmails);

    private static IRegistrationsFacade FacadeReturning(
        TicketedEventId eventId,
        IReadOnlyList<RegistrationListItemDto> candidates)
    {
        var facade = Substitute.For<IRegistrationsFacade>();
        facade.GetRegistrationsAsync(
                TeamId.Value,
                eventId.Value,
                Arg.Is<QueryRegistrationsDto>(q => MatchesReconfirmQuery(q)),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(candidates));
        facade.GetReconfirmDeliveryStateAsync(
                TeamId.Value,
                eventId.Value,
                Arg.Any<ReconfirmDeliveryQuery>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.Arg<ReconfirmDeliveryQuery>()!;
                var candidate = candidates.Single(r => r.RegistrationId == query.RegistrationId);
                return new ReconfirmDeliveryState.Allowed(
                    candidate.CreatedAt,
                    TimeSpan.FromHours(1),
                    candidate.EffectiveMaxReconfirmationEmails,
                     DateTimeOffset.MaxValue,
                     DateTimeOffset.MaxValue, "UTC", [], []);
            });
        return facade;
    }

    private static bool MatchesReconfirmQuery(QueryRegistrationsDto? query) =>
        query is not null
        && query.RegistrationStatus == RegistrationStatus.Registered
        && query.HasReconfirmed == false;

    private static EmailLog ReconfirmEmailLog(
        TicketedEventId eventId,
        Guid? registrationId,
        string email,
        DateTimeOffset sentAt,
        Guid? registrationCycleId = null,
        EmailLogStatus status = EmailLogStatus.Sent) =>
        EmailLog.Create(TeamId, eventId, $"reconfirm:{Guid.NewGuid():N}", EmailAddress.From(email),
            BuiltInEmailTemplateNames.Reconfirmation, "Please reconfirm", status, sentAt, sentAt,
            registrationId: registrationId is null ? null : RegistrationId.From(registrationId.Value),
            registrationCycleId: registrationCycleId is null ? null : RegistrationCycleId.From(registrationCycleId.Value));

    private static EmailLog UnsentReconfirmEmailLog(
        TicketedEventId eventId,
        Guid registrationId,
        string email,
        EmailLogStatus status,
        DateTimeOffset statusUpdatedAt) =>
        EmailLog.Create(TeamId, eventId, $"reconfirm:{Guid.NewGuid():N}", EmailAddress.From(email),
            BuiltInEmailTemplateNames.Reconfirmation, "Please reconfirm", status, null, statusUpdatedAt,
            registrationId: RegistrationId.From(registrationId));

    private SendReconfirmationEmailsJob BuildJob(
        IRegistrationsFacade facade,
        TimeProvider timeProvider,
        bool invalidSettings = false,
        ILogger<SendReconfirmationEmailsJob>? logger = null)
    {
        var ctx = Environment.EmailDatabase.Context;
        var services = new ServiceCollection()
            .AddScoped<IEmailWriteStore>(_ => new TestEmailWriteStore(ctx))
            .AddSingleton<IEmailReadStore>(_ => ctx)
            .AddScoped<IRegistrationsFacade>(_ => facade)
            .AddScoped<ISmtpTransportSettingsResolver>(_ => new SmtpTransportSettingsResolver(
                Options.Create(new SystemEmailOptions
                {
                    SmtpHost = "smtp.example.com",
                    SmtpPort = 587,
                    FromAddress = "tickets@admitto.org",
                    AuthMode = invalidSettings ? "Basic" : "None"
                })))
            .AddSingleton<IEmailRenderer, ScribanEmailRenderer>()
            .AddScoped<ITransactionalEmailComposer>(provider =>
                new RecordingTransactionalEmailComposer(
                    new TransactionalEmailComposer(
                        provider.GetRequiredService<IEmailReadStore>(),
                        provider.GetRequiredService<IEmailRenderer>(),
                        Options.Create(new PublicEventLinksOptions { BaseUrl = "https://tickets.example.com" })),
                    () => _eventCompositionScopeCreations++))
            .AddSingleton<ISmtpBatchSender>(_lastSender = new FakeSmtpBatchSender())
            .AddSingleton<IOptionsMonitor<EmailDeliveryOptions>>(
                new StaticOptionsMonitor<EmailDeliveryOptions>(new EmailDeliveryOptions
                {
                    PerMessageDelay = TimeSpan.Zero,
                    InlineRetryDelay = TimeSpan.Zero
                }))
            .AddKeyedScoped<IOutbox>(EmailModule.Key, (_, _) => new Outbox(ctx))
            .AddKeyedScoped<IUnitOfWork>(EmailModule.Key, (_, _) => new UnitOfWork<EmailDbContext>(
                ctx, new NoOpOutboxMessageSender(), NullLogger<UnitOfWork<EmailDbContext>>.Instance))
            .BuildServiceProvider();

        return new SendReconfirmationEmailsJob(
            ctx,
            services.GetRequiredService<IServiceScopeFactory>(),
            timeProvider,
            logger ?? NullLogger<SendReconfirmationEmailsJob>.Instance);
    }

    private sealed class RecordingTransactionalEmailComposer(
        ITransactionalEmailComposer inner,
        Action onReconfirmationScopeCreated) : ITransactionalEmailComposer
    {
        public ValueTask<ReconfirmationEmailCompositionScope> CreateReconfirmationScopeAsync(
            TeamId teamId,
            TicketedEventId eventId,
            CancellationToken cancellationToken = default)
        {
            onReconfirmationScopeCreated();
            return inner.CreateReconfirmationScopeAsync(
                teamId,
                eventId,
                cancellationToken);
        }

        public ValueTask<RenderedTransactionalEmail> ComposeAsync(
            TransactionalEmailIntent composition,
            CancellationToken cancellationToken = default) =>
            inner.ComposeAsync(composition, cancellationToken);
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed record LogEntry(
        LogLevel Level,
        string Message,
        IReadOnlyDictionary<string, object?> Properties);

    private static LogEntry CompletionLog(RecordingLogger<SendReconfirmationEmailsJob> logger) =>
        logger.Entries.Single(entry => entry.Message.StartsWith(
            "Reconfirmation email run completed", StringComparison.Ordinal));

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull =>
            NullLogger<T>.Instance.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? pairs.ToDictionary(pair => pair.Key, pair => pair.Value)
                : new Dictionary<string, object?>();
            Entries.Add(new LogEntry(logLevel, formatter(state, exception), properties));
        }
    }

    private static IJobExecutionContext JobContext(CancellationToken cancellationToken = default)
    {
        var context = Substitute.For<IJobExecutionContext>();
        context.CancellationToken.Returns(cancellationToken);
        return context;
    }

    private sealed class TestEmailWriteStore(EmailDbContext context) : IEmailWriteStore
    {
        public DbSet<EmailLog> EmailLog => context.EmailLog;
        public DbSet<ReconfirmPolicyCloseEvaluation> ReconfirmPolicyCloseEvaluations =>
            context.ReconfirmPolicyCloseEvaluations;
    }

    private async Task<List<EmailLog>> LoadEmailLogsAsync()
    {
        Environment.EmailDatabase.Context.ChangeTracker.Clear();
        return await Environment.EmailDatabase.Context.EmailLog.AsNoTracking().ToListAsync();
    }

    private async Task<List<OutboxMessage>> LoadOutboxMessagesAsync()
    {
        Environment.EmailDatabase.Context.ChangeTracker.Clear();
        return await Environment.EmailDatabase.Context.OutboxMessages.AsNoTracking().ToListAsync();
    }

    private static IReadOnlyList<Guid> GetRegistrationIds(JsonDocument payload) =>
        payload.RootElement.GetProperty("registrationIds")
            .EnumerateArray()
            .Select(x => x.GetGuid())
            .ToList();
}
