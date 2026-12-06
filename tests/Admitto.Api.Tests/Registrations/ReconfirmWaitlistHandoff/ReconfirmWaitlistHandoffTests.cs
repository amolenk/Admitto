using System.Net;
using System.Net.Http.Json;
using Amolenk.Admitto.Api.Tests.Infrastructure;
using Amolenk.Admitto.Core.Registrations.Contracts;
using Amolenk.Admitto.Core.Registrations.Contracts.ValueObjects;
using Amolenk.Admitto.Core.Registrations.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Amolenk.Admitto.Api.Tests.Registrations.ReconfirmWaitlistHandoff;

[TestClass]
public sealed class ReconfirmWaitlistHandoffTests(TestContext testContext) : EndToEndTestBase
{
    // Given unreconfirmed and reconfirmed attendees holding seats in two full workshops with waiting attendees
    // When reconfirmation expiry is delivered and the waiting attendees claim the resulting offers
    // Then only unreconfirmed attendees are cancelled and every freed seat is offered and reclaimed
    [TestMethod]
    public async Task ReconfirmExpiry_TwoWorkshops_ReleasesOffersAndReclaimsSeats()
    {
        var fixture = ReconfirmWaitlistHandoffFixture.TwoWorkshopsWithWaitingAttendees();
        await fixture.SetupAsync(Environment);
        await fixture.EnqueueExpiryAsync(Environment, testContext.CancellationToken);

        // Two cancellation emails and one offer per waiting attendee per workshop.
        var emails = await Environment.Email.WaitForAsync(6, TimeSpan.FromSeconds(90), testContext.CancellationToken);
        emails.Count.ShouldBe(6);
        var recipients = emails.Select(e => e.GetProperty("to")[0].GetProperty("address").GetString()).ToList();
        recipients.Count(r => r == "registered0@example.com").ShouldBe(1);
        recipients.Count(r => r == "registered1@example.com").ShouldBe(1);
        recipients.ShouldNotContain("registered2@example.com");
        recipients.Count(r => r == "waiting0@example.com").ShouldBe(2);
        recipients.Count(r => r == "waiting1@example.com").ShouldBe(2);

        var db = Environment.RegistrationsDatabase.Context;
        db.ChangeTracker.Clear();
        var registrations = await db.Registrations.AsNoTracking().ToListAsync(testContext.CancellationToken);
        foreach (var id in fixture.ExpiringRegistrationIds)
        {
            var registration = registrations.Single(r => r.Id == id);
            registration.Status.ShouldBe(RegistrationStatus.Cancelled);
            registration.CancellationReason.ShouldBe(CancellationReason.ReconfirmAutoCancel);
        }
        registrations.Single(r => r.Id == fixture.ReconfirmedRegistrationId).Status.ShouldBe(RegistrationStatus.Registered);
        var catalog = await db.TicketCatalogs.AsNoTracking().SingleAsync(testContext.CancellationToken);
        foreach (var workshop in catalog.TicketTypes)
        {
            workshop.PublicUsedCapacity.ShouldBe(1);
            workshop.WaitlistHeldCapacity.ShouldBe(2);
            workshop.AvailableCapacity.ShouldBe(0);
        }
        var coupons = await db.Coupons.AsNoTracking().ToListAsync(testContext.CancellationToken);
        coupons.Count.ShouldBe(4);

        using var partnerClient = Environment.CreatePartnerApiClient(ApiKeyTestHelper.TestRawKey);
        foreach (var id in fixture.WaitingRegistrationIds)
        {
            var attendee = registrations.Single(r => r.Id == id);
            var selected = new List<Guid>();
            foreach (var workshopId in fixture.WorkshopIds)
            {
                var coupon = coupons.Single(c => c.Email == attendee.Email && c.AllowedTicketTypeIds.Contains(workshopId));
                selected.Add(workshopId.Value);
                var response = await partnerClient.PutAsJsonAsync(fixture.PartnerRoute(id), new
                {
                    FirstName = attendee.FirstName.Value,
                    LastName = attendee.LastName.Value,
                    RegisterTicketTypeIds = selected.ToArray(),
                    WaitlistTicketTypeIds = fixture.WorkshopIds.Select(w => w.Value).Except(selected).ToArray(),
                    CouponCode = coupon.Code.Value
                }, testContext.CancellationToken);
                response.StatusCode.ShouldBe(HttpStatusCode.OK);
            }
        }

        // Wait for all four ticket-change emails too, leaving no queued delivery work for the next test.
        (await Environment.Email.WaitForAsync(10, TimeSpan.FromSeconds(60), testContext.CancellationToken)).Count.ShouldBe(10);
        db.ChangeTracker.Clear();
        catalog = await db.TicketCatalogs.AsNoTracking().SingleAsync(testContext.CancellationToken);
        foreach (var workshop in catalog.TicketTypes)
        {
            workshop.PublicUsedCapacity.ShouldBe(3);
            workshop.WaitlistHeldCapacity.ShouldBe(0);
            workshop.WaitlistQueuedCount.ShouldBe(0);
        }
        foreach (var id in fixture.WaitingRegistrationIds)
        {
            var attendee = await db.Registrations.AsNoTracking().SingleAsync(r => r.Id == id, testContext.CancellationToken);
            attendee.Status.ShouldBe(RegistrationStatus.Registered);
            attendee.Tickets.Select(t => t.Id).ShouldBe(fixture.WorkshopIds, ignoreOrder: true);
            attendee.Tickets.ShouldAllBe(t => t.Mode == ClaimMode.Public);
        }
    }
}
