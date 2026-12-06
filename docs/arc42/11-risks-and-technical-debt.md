# 11. Risks and technical debt

## 11.1 Known risks

| Risk | Impact | Likelihood | Mitigation |
| :--- | :----- | :--------- | :--------- |
| Module boundary erosion over time | High — coupling makes independent evolution impossible | Medium | Enforce via project structure, facades, and code review |
| Single PostgreSQL instance is a shared failure domain | High — all modules go down together | Low (managed DB) | Acceptable for target scale; schema isolation enables future split |
| No continuous-integration pipeline | High — changes can merge without architecture or automated-test verification | Medium | Track a CI-pipeline initiative that runs architecture tests before the full suite on every pull request |

## 11.2 Technical debt

| Item | Impact | Priority | Notes |
| :--- | :----- | :------- | :---- |
| Worker host is stubbed | Outbox retry and scheduled jobs don't run | High | Background processing pipeline not yet implemented |
| Outbox orphan dispatch path is TODO | Messages could get stuck if best-effort dispatch fails and worker isn't running | High | Depends on worker implementation |
| Registration aggregate partially commented out | Registrations module is incomplete | Medium | Under active refactoring |
| Registrations infrastructure (DbContext) not implemented | No persistence for registrations | Medium | Blocked on domain stabilization |
| Admin UI not wired into AppHost | Local dev requires manual UI startup | Low | `cd src/Admitto.UI.Admin && pnpm dev` works standalone |
| Admin UI dead code and unused dependencies | Maintenance burden, confusion for contributors | Medium | Tracked in audit plan; dead components, commented-out code blocks, and unused npm packages to remove |
| Admin UI has no tests | No regression safety for frontend changes | Medium | Test infrastructure (Vitest + React Testing Library) to be added |
| Admin UI has no error boundaries | Runtime errors crash pages with no recovery | Low | Add `error.tsx` files per route segment |
| Waitlist offer decision spans two aggregates at registration close | Reopening the registration window at the same moment as a cancellation can leave one freed seat unoffered until the next waitlist trigger | Low | `ProcessWaitlistNotificationsHandler` reads `ClosesAt` from `TicketedEvent` but writes the `TicketCatalog`, so neither row's `xmin` token covers the decision ([§8.14](08-crosscutting-concepts.md#waitlist-held-capacity)). Accepted: it is rare, the seat stays publicly available, and the next cancellation, expired offer or capacity change offers it |
| Terminal reconfirmation expiry can be discarded after an unrelated catalog update | An unreconfirmed attendee can retain their seats permanently after the policy closes | Medium | `CancelUnreconfirmedRegistrationsHandler` skips references whose `TicketCatalogVersion` differs from the live catalog, including capacity changes caused by other registrations, cancellations, or waitlist offers. The inbox records the message as processed, while `SendReconfirmationEmailsJob.EvaluatePolicyCloseAsync` records the close evaluation only once, so there is no automatic reevaluation after close. Replace the broad catalog-version guard with authoritative reconfirmation-relevant validation or add durable reevaluation of skipped terminal candidates |
| E2E suite deletes and recreates the queue before every test | Forces a link detach on the running Worker 200+ times per run, a long-standing source of Service Bus flakiness in `Admitto.Api.Tests` | Medium | `MessagingTestContext.ResetAsync` could drain the queue and its dead-letter queue instead of calling `DeleteQueueAsync`/`CreateQueueAsync`, so the consumer never has to reconnect |
| Coupon listing has no pagination | A team with very many coupons loads them all in one response | Low | Deliberately deferred: no team in this deployment has enough coupons to matter yet. Add when `ListCouponsHandler` needs it |
| Organisers can't manage coupons from the Admin UI | Coupons can only be created and inspected through the Admin API | Low | Deliberately deferred: coupons are created by partner/API integrations today, not by organisers directly. Scope a separate ticket (create, list, detail pages) if that changes |
