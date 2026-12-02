(() => {
    const refresh = document.querySelector('meta[http-equiv="refresh"]');
    const seconds = Number(refresh?.content);
    if (!Number.isFinite(seconds) || seconds <= 0) return;

    function startCountdown() {
        const navigation = performance.getEntriesByType('navigation')[0];
        const pageLoadedAt = navigation?.loadEventStart || performance.now();
        const deadline = pageLoadedAt + seconds * 1000;

        function updateCountdown() {
            const countdown = document.getElementById('refresh-countdown');
            if (!countdown) return;

            const remaining = Math.max(0, Math.ceil((deadline - performance.now()) / 1000));
            const minutes = Math.floor(remaining / 60);
            const seconds = String(remaining % 60).padStart(2, '0');
            const label = `${minutes}:${seconds}`;
            if (countdown.textContent !== label) countdown.textContent = label;
        }

        updateCountdown();
        window.setInterval(updateCountdown, 250);
        document.addEventListener('visibilitychange', updateCountdown);
    }

    if (document.readyState === 'complete') startCountdown();
    else window.addEventListener('load', startCountdown, { once: true });
})();
