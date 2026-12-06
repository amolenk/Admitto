/** Normalize a local clock time entered in 24-hour or AM/PM notation to HH:mm. */
export function normalizeLocalTime(value: string): string | undefined {
    const match = /^(\d{1,2}):(\d{2})\s*(AM|PM)?$/i.exec(value.trim());
    if (!match) return undefined;

    let hour = Number(match[1]);
    const minute = Number(match[2]);
    const period = match[3]?.toUpperCase();
    if (minute > 59) return undefined;

    if (period) {
        if (hour < 1 || hour > 12) return undefined;
        hour = hour % 12 + (period === "PM" ? 12 : 0);
    } else if (hour > 23) {
        return undefined;
    }

    return `${String(hour).padStart(2, "0")}:${String(minute).padStart(2, "0")}`;
}
