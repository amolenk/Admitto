using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Amolenk.Admitto.Api.Tests.Infrastructure;
using Amolenk.Admitto.Core.Email.Application.Sending;
using Amolenk.Admitto.Testing.Infrastructure.TestContexts;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Amolenk.Admitto.Api.Tests.Registrations.ReconfirmationEmails;

[TestClass]
public sealed class ReconfirmationEmailsTests(TestContext testContext) : EndToEndTestBase
{
    // Given held tickets with a one-email limit and two waitlists plus a waitlist-only attendee
    // When the real Worker sends a reconfirmation email and the attendee reconfirms through the Partner API
    // Then the advertised deadline precedes cancellation eligibility and reconfirming grants no waitlisted tickets
    [TestMethod]
    public async Task Reconfirmation_MixedTickets_DeliversFinalWarningWithoutGrantingWaitlistedPlaces()
    {
        var fixture = ReconfirmationEmailsFixture.WithMixedTicketsAndWaitlists();
        await fixture.SetupAsync(Environment);

        var emails = await Environment.Email.WaitForAsync(1, TimeSpan.FromSeconds(90), testContext.CancellationToken);
        var email = emails.ShouldHaveSingleItem();
        email.GetProperty("to")[0].GetProperty("address").GetString().ShouldBe("mixed@example.com");
        email.GetProperty("subject").GetString().ShouldStartWith("Final reminder:");
        foreach (var key in new[] { "text", "html" })
        {
            var body = email.GetProperty(key).GetString()!;
            body.ShouldContain("This is your final reconfirmation reminder.");
            body.ShouldContain("Please reconfirm by");
            body.ShouldContain("(Europe/Amsterdam)");
            body.ShouldContain("your entire registration may be cancelled, including all confirmed tickets");
            body.ShouldContain("Conference");
            body.ShouldContain("Workshop A");
            body.ShouldContain("You remain on the waiting lists for:");
            body.ShouldContain("Workshop B");
            body.ShouldContain("Workshop C");
            body.ShouldContain("Reconfirming does not guarantee a place for any waitlisted ticket.");
            body.ShouldContain("we'll email you an offer, which you'll need to claim.");
        }

        var deadlineMatch = Regex.Match(email.GetProperty("text").GetString()!,
            @"Please reconfirm by (?<deadline>\d{1,2} \w+ \d{4}, \d{2}:\d{2}) \(Europe/Amsterdam\)");
        deadlineMatch.Success.ShouldBeTrue();
        var localDeadline = DateTime.ParseExact(deadlineMatch.Groups["deadline"].Value,
            "d MMMM yyyy, HH:mm", CultureInfo.InvariantCulture);
        var displayedDeadline = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(
            localDeadline, TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam")));
        var sentAt = await fixture.WaitForReminderSentAtAsync(Environment, testContext.CancellationToken);
        displayedDeadline.ShouldBeLessThanOrEqualTo(sentAt.AddHours(1));

        using var partner = Environment.CreatePartnerApiClient(ApiKeyTestHelper.TestRawKey);
        var response = await partner.PostAsync(
            $"/api/events/{fixture.EventSlug}/registrations/{fixture.AttendeeId.Value}/reconfirm", null,
            testContext.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var db = Environment.RegistrationsDatabase.Context;
        db.ChangeTracker.Clear();
        var attendee = await db.Registrations.AsNoTracking().SingleAsync(r => r.Id == fixture.AttendeeId,
            testContext.CancellationToken);
        attendee.HasReconfirmed.ShouldBeTrue();
        attendee.Tickets.Select(t => t.Name.Value).ShouldBe(["Conference", "Workshop A"], ignoreOrder: true);
        var waitlists = await db.Waitlists.AsNoTracking().Where(w => w.EventId == fixture.EventId)
            .ToListAsync(testContext.CancellationToken);
        waitlists.Count.ShouldBe(2);
        waitlists.ShouldAllBe(w => w.HasActiveEntry(attendee.Email));
        await EmailPreviewWriter.WriteAsync("real-smtp-final-with-waitlists",
            "E2E test: real recurring Worker and MailDev SMTP capture", new EmailMessage(
                "mixed@example.com", "Alice Attendee", email.GetProperty("subject").GetString()!,
                email.GetProperty("text").GetString()!, email.GetProperty("html").GetString()!));
    }
}
