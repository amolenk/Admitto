# 10. Quality requirements

Quality goals from [chapter 1](01-introduction-and-goals.md) are made concrete here.

## 10.1 Quality scenarios

| ID | Quality | Stimulus | Response | Metric / target | Chapter 1 goal |
| :- | :------ | :------- | :------- | :-------------- | :------------- |
| Q-01 | Maintainability | Developer adds a new use case to a module | Change is contained within the module's project | Zero cross-module code changes | #1 |
| Q-02 | Reliability | Concurrent registrations for the last ticket | One succeeds, one gets a conflict error | Optimistic concurrency enforced via `Version` column | #2 |
| Q-03 | Reliability | Outbox dispatch fails after transaction commit | Message stays in outbox table for background retry | No messages lost | #2 |
| Q-04 | Security | Unauthenticated request to admin endpoint | 401 returned before handler executes | JWT validation runs in middleware | #4 |
| Q-05 | Operational simplicity | Operator deploys a new version | Single build artifact per host; no service mesh or discovery required | One container image per host, shared database and queue | #3 |
| Q-06 | Attendance reliability/security | Admin scanner submits a raw QR `RegistrationId` for a selected team/event | Only the scoped registration is checked in; cancelled/wrong-scope registrations are rejected, date boundaries do not block an Active event, and concurrent attempts yield exactly one `Success` while all competitors receive `AlreadyCheckedIn` with the persisted timestamp | Server-side scope validation, one-way `CheckedInAt`, deterministic concurrent-scan reconciliation; expected count excludes cancelled and includes unreconfirmed registrations | #2 / #4 |

## 10.2 Test strategy

### Project test structure

Admitto uses three complementary test suites:

| Project | Tests | Database | Dependencies |
| :------ | :---- | :------- | :----------- |
| `Admitto.Core.DomainTests` | Aggregate invariants, value objects, domain logic | None (pure in-memory) | Direct entity construction via builders |
| `Admitto.Core.IntegrationTests` | Handler integration, query results, event-driven workflows, jobs, persistence | Real PostgreSQL via Aspire | Aspire AppHost, Respawn, NSubstitute for cross-module facades |
| `Admitto.Api.Tests` | Routing, validation, authorization, and full HTTP pipeline behavior | Real PostgreSQL via Aspire | Aspire AppHost, real HTTP pipeline, test auth helpers |

**Guiding principle:** Domain tests verify *business rules* in isolation; module integration tests verify *application orchestration* with real infrastructure; API tests verify the *full HTTP pipeline*.

### Aspire integration test infrastructure

Module integration tests and API tests run against a real PostgreSQL database managed by .NET Aspire:

1. **`AssemblySetup`** — `[AssemblyInitialize]` starts the Aspire `IntegrationTestAppHost` once per assembly, waits for `admitto-db` health, and creates the shared `IntegrationTestEnvironment`.
2. **`IntegrationTestEnvironment`** — wraps a `DatabaseTestContext<TDbContext>` that creates the database from EF Core migrations and initializes Respawn.
3. **`AspireIntegrationTestBase`** — abstract base class; `[TestInitialize]` resets the database via Respawn before each test to guarantee isolation.

Test classes inherit `AspireIntegrationTestBase` and receive `TestContext` via primary constructor:

```csharp
[TestClass]
public sealed class CreateCouponTests(TestContext testContext) : AspireIntegrationTestBase
{
    [TestMethod]
    public async ValueTask CreateCoupon_ValidInput_PersistsCouponAndRaisesDomainEvent()
    {
        // Arrange — fixture + handler
        // Act — handler.HandleAsync(command, testContext.CancellationToken)
        // Assert — Environment.Database.AssertAsync(...)
    }
}
```

### Fixture pattern

Fixtures encapsulate test data seeding and mock configuration behind **static factory methods** that read like scenario descriptions:

```csharp
internal sealed class ListCouponsFixture
{
    // Private constructor — only static factories allowed.
    private ListCouponsFixture() { }

    public static ListCouponsFixture EmptyList() => new();
    public static ListCouponsFixture WithCoupons() => new() { _seedCoupons = true };
    public static ListCouponsFixture WithMixedSources() => new() { _seedMixedSources = true };

    public async ValueTask SetupAsync(IntegrationTestEnvironment environment) { /* seed via SeedAsync */ }
}
```

**Rules:**
- One fixture class per use-case folder (same folder as the test class).
- Use `Environment.Database.SeedAsync(dbContext => { ... })` for data insertion.
- Use `Environment.Database.AssertAsync(async dbContext => { ... })` for post-act assertions (saves context first).
- Use `Environment.Database.WithContextAsync(...)` for read-only assertions without saving.

### Builder reuse

Builders (e.g. `CouponBuilder`) live in `Admitto.Testing` and are shared across all test projects. This ensures test data construction is consistent across all test tiers.

**Important:** When seeding coupons or other time-sensitive entities for integration tests, always set explicit future expiry dates (e.g. `DateTimeOffset.UtcNow.AddDays(30)`). The builder defaults use fixed past dates that work for domain tests (which control `now`) but cause status mismatches in integration tests that use `DateTimeOffset.UtcNow`.

### Cross-module facade mocking

Cross-module dependencies (e.g. `IOrganizationFacade`) are mocked with **NSubstitute** in the fixture, not resolved from DI:

```csharp
public IOrganizationFacade OrganizationFacade { get; } = Substitute.For<IOrganizationFacade>();

// In SetupAsync:
OrganizationFacade
    .GetTicketTypesAsync(EventId.Value, Arg.Any<CancellationToken>())
    .Returns(ticketTypes);
```

Handlers are constructed directly with the mock + real DbContext:

```csharp
private static CreateCouponHandler NewCreateCouponHandler(CreateCouponFixture fixture) =>
    new(fixture.OrganizationFacade, Environment.Database.Context);
```

### Test naming convention

All tests use: `{Method}_{Condition}_{ExpectedOutcome}`

Domain tests describe aggregate invariants — business rules that hold regardless of which feature exercises them. They must **never** reference feature-specific IDs.

Examples: `Create_UnknownTicketType_ThrowsUnknownTicketTypesError`, `Redeem_DifferentEmail_ThrowsEmailMismatch`

**Integration and API tests** (`Admitto.Core.IntegrationTests`, `Admitto.Api.Tests`) use the same convention, focussing on the use-case entry point and observable outcome:

Example: `CreateCoupon_ValidInput_PersistsCouponAndRaisesDomainEvent`

### Error assertion pattern

Use `ErrorResult.CaptureAsync(...)` to capture domain errors, then assert with `ShouldMatch`:

```csharp
var result = await ErrorResult.CaptureAsync(
    async () => { await sut.HandleAsync(command, ct); });

result.Error.ShouldMatch(Coupon.Errors.ExpiryMustBeInFuture);
```

### Attendance check-in coverage

Domain tests cover the one-way check-in and cancellation/check-in reciprocal invariant. Integration/API tests cover raw QR validation under the selected team/event, Active-only behavior without start/end gating, timestamp-only activity projection, expected-attendee counting, and concurrent-scan reconciliation (`Success` once; `AlreadyCheckedIn` with the persisted timestamp for competitors). The runtime sequence is documented in [§6.6.3](06-runtime-view.md#663-admin-qr-check-in).

### Reconfirmation-to-waitlist coverage

`SendReconfirmationEmailsJobTests` covers reminder intervals, cycle-scoped successful-email limits, and the one-time policy-close evaluation, including full final-response-period protection and delayed-evaluation boundaries.
It also verifies cancellation warnings, final-subject selection, event-local response deadlines, deadline omission near campaign close, and separate confirmed-ticket/waitlist wording in HTML and plain text.
Deadline regression tests verify that partial-minute deadlines are rounded down for display, that cancellation cannot become eligible before the advertised deadline, and that full-precision campaign-close protection is checked before rounding.
`GetReconfirmDeliveryStateTests` verifies authoritative ticket names and active waitlist names without letting waitlisted ticket limits affect the held-ticket maximum.
`Admitto.Api.Tests/Registrations/ReconfirmationEmails/` exercises the real recurring Worker and SMTP delivery, checks the advertised deadline against the persisted successful-send timestamp, then reconfirms through the Partner API to verify that waiting-list entries stay queued and grant no tickets.
The E2E AppHost overrides the Worker evaluation interval to one minute; production scheduling is unchanged.
For local visual review, `bash scripts/test-reconfirmation-emails.sh` runs the architecture checks and selected reminder scenarios, then retains nine HTML/plain-text email captures and a review index under a fresh `artifacts/reconfirmation-emails/run-*` directory.
Eight captures come from the tested composition pipeline with fake SMTP, and one is captured from the real Worker through MailDev; the Aspire-backed test stack is disposable and does not clear the developer's demo data or existing inbox.
`EmailPreviewWriter` writes captures only when the script supplies `ADMITTO_EMAIL_PREVIEW_DIRECTORY`; ordinary test runs produce no preview files.
`ReconfirmAutoExpiredIntegrationEventHandlerTests` covers cancellation eligibility, reconfirmed/checked-in protection, idempotency, and stale cycle/ticket/catalog guards.
`Admitto.Api.Tests/Registrations/ReconfirmWaitlistHandoff/` starts at the evaluator's persisted expiry event and exercises the real Worker, outbox retry, Service Bus, transactional domain-event dispatch, cancellation/offer emails, and attendee coupon redemption through the Partner HTTP endpoint across two workshops.
The E2E fixture deliberately omits the projected reconfirmation policy to prevent the recurring scheduler from racing this downstream test; scheduler selection remains covered separately by the job integration tests.
The terminal catalog-version invalidation gap is recorded in [chapter 11](11-risks-and-technical-debt.md).
The Admin UI's `e2e/reconfirm-policy.spec.ts` exercises real keyboard entry and persistence of overnight AM/PM quiet hours.
Both quiet-hours forms accept 24-hour and AM/PM text through `app/lib/local-times.ts`, normalize to `HH:mm` before adding seconds to the API request, and reject incomplete or invalid clock times without relying on browser-native segmented time editors.

## Done-when

- [x] Each quality goal from chapter 1 has at least one scenario.
- [x] Each scenario has a measurable metric or acceptance criterion.
- [x] Scenarios link back to the relevant chapter 1 quality goal.
