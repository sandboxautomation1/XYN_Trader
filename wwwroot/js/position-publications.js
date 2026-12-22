window.positionPublications = {
    async copyLevels(text) {
        try {
            await navigator.clipboard.writeText(text);
            return true;
        } catch {
            return false;
        }
    },
    getLastRead() {
        const key = "xyn.positions.lastRead";
        let value = Number(localStorage.getItem(key));
        if (!Number.isFinite(value) || value <= 0) {
            value = Date.now();
            localStorage.setItem(key, String(value));
        }
        return value;
    },
    markRead() {
        const value = Date.now();
        localStorage.setItem("xyn.positions.lastRead", String(value));
        return value;
    }
};
