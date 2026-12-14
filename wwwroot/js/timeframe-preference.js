const storageKey = "xyn-trader.timeframe";

export function get() {
    return window.localStorage.getItem(storageKey);
}

export function set(timeframe) {
    window.localStorage.setItem(storageKey, timeframe);
}
