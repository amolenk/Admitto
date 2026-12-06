import { describe, expect, it } from "vitest";

import { normalizeLocalTime } from "./local-times";

describe("normalizeLocalTime", () => {
    // Given a local time in 24-hour or AM/PM notation
    // When it is normalized
    // Then it produces the same canonical HH:mm value regardless of browser locale
    it.each([
        ["20:00", "20:00"],
        ["08:00", "08:00"],
        ["8:00 PM", "20:00"],
        ["8:00AM", "08:00"],
        [" 8:30 pm ", "20:30"],
        ["12:00 AM", "00:00"],
        ["12:00 PM", "12:00"],
        ["0:00", "00:00"],
        ["23:59", "23:59"],
    ])("normalizes %s to %s", (input, expected) => {
        expect(normalizeLocalTime(input)).toBe(expected);
    });

    // Given a missing, partial, or out-of-range clock time
    // When it is normalized
    // Then it is rejected rather than inventing a valid time
    it.each(["", "8", "8:", "8:0", "24:00", "20:60", "0:00 AM", "13:00 PM", "-1:00", "08:00:00"])(
        "rejects %s", (input) => {
            expect(normalizeLocalTime(input)).toBeUndefined();
        },
    );
});
