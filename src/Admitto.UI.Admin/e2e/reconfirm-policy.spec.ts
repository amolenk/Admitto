import { expect, test, type Locator } from "@playwright/test";
import { resolveDemoContext } from "./support/demo-data";
import { gotoEventSettings } from "./support/navigation";
import { appUrl } from "./support/runtime";

async function enterTimeWithKeyboard(input: Locator, period: "AM" | "PM") {
    // Exercise real keyboard entry, not fill(), which assigns a complete value
    // atomically and hides native time-editor problems with partial times.
    await input.focus();
    await input.pressSequentially(`8:00 ${period}`);
    await input.press("Tab");
}

// Given an organizer enabling overnight quiet hours on a reconfirmation policy
// When they type 8 PM and 8 AM into the time fields and save
// Then both times persist without a missing-times validation error
test("saves overnight reconfirmation quiet hours entered with the keyboard", async ({ page }) => {
    test.setTimeout(60_000);
    const { team, event } = await resolveDemoContext(page);
    const eventUrl = appUrl(`/api/teams/${team.teamId}/events/${event.id}`);
    const policyUrl = appUrl(`/api/teams/${team.teamId}/events/${event.id}/reconfirm-policy`);
    const original = await (await page.request.get(eventUrl)).json();
    const policy = original.reconfirmPolicy ?? {
        opensAt: new Date(Date.now() - 86_400_000).toISOString(),
        closesAt: new Date(new Date(original.startsAt).getTime() - 86_400_000).toISOString(),
        minEmailIntervalHours: 48,
    };

    try {
        expect((await page.request.put(policyUrl, { data: {
            ...policy, quietHoursStart: null, quietHoursEnd: null, expectedVersion: Number(original.version),
        } })).ok()).toBeTruthy();
        await gotoEventSettings(page, team.teamId, event.id, "policies");
        const form = page.getByRole("heading", { name: "Reconfirmation policy", exact: true }).locator("../../..");
        await form.getByRole("switch").check();
        const start = form.locator('input[name="quietHoursStart"]');
        const end = form.locator('input[name="quietHoursEnd"]');
        await enterTimeWithKeyboard(start, "PM");
        await enterTimeWithKeyboard(end, "AM");
        const saved = page.waitForResponse(response => response.url() === policyUrl && response.request().method() === "PUT", { timeout: 5_000 });
        await form.getByRole("button", { name: "Save changes" }).click();
        expect((await saved).ok()).toBeTruthy();
        await expect(form.getByText("Enter both quiet-hours times")).not.toBeVisible();
        const persisted = await (await page.request.get(eventUrl)).json();
        expect(persisted.reconfirmPolicy.quietHoursStart).toBe("20:00:00");
        expect(persisted.reconfirmPolicy.quietHoursEnd).toBe("08:00:00");
        await form.screenshot({ path: test.info().outputPath("quiet-hours.png") });
    } finally {
        const current = await (await page.request.get(eventUrl)).json();
        expect((await page.request.put(policyUrl, { data: {
            ...(original.reconfirmPolicy ?? {
                opensAt: null, closesAt: null, minEmailIntervalHours: null,
                quietHoursStart: null, quietHoursEnd: null,
            }),
            expectedVersion: Number(current.version),
        } })).ok()).toBeTruthy();
    }
});
