// Staleness check for the Google SecOps Cases page.
// Runs in the browser, so it still works if the server-side refresh timer stops or the connection drops.
// The page renders data-last-success (Unix ms), data-paused and data-error on the wrapper;
// this script only sets data-freshness and the "Xm ago" text, which the page never renders itself.

const StaleAfterMs = 2 * 60 * 1000;   // amber "Last updated Xm ago"
const ExpiredAfterMs = 5 * 60 * 1000; // red, with a Reload page button
const CheckEveryMs = 10 * 1000;

const timers = new WeakMap();

function formatAge(ms) {
    const minutes = Math.floor(ms / 60000);
    if (minutes < 60) {
        return `${minutes}m`;
    }
    const hours = Math.floor(minutes / 60);
    return `${hours}h ${minutes % 60}m`;
}

function check(element) {
    const lastSuccess = Number(element.dataset.lastSuccess || 0);
    const paused = element.dataset.paused === "true";

    // Nothing loaded yet, or auto-refresh is intentionally off for long ranges
    if (!lastSuccess || paused) {
        element.dataset.freshness = "fresh";
        return;
    }

    const age = Date.now() - lastSuccess;
    element.dataset.freshness = age >= ExpiredAfterMs ? "expired" : age >= StaleAfterMs ? "stale" : "fresh";

    const ageText = element.querySelector(".stale-age");
    if (ageText) {
        ageText.textContent = formatAge(age);
    }
}

export function watchFreshness(element) {
    if (!element || timers.has(element)) {
        return;
    }

    check(element);
    timers.set(element, setInterval(() => check(element), CheckEveryMs));

    // Re-check straight away when the page re-renders with a new timestamp
    const observer = new MutationObserver(() => check(element));
    observer.observe(element, { attributes: true, attributeFilter: ["data-last-success", "data-paused"] });
    element._freshnessObserver = observer;
}

export function stopWatching(element) {
    if (!element) {
        return;
    }

    clearInterval(timers.get(element));
    timers.delete(element);
    element._freshnessObserver?.disconnect();
}
