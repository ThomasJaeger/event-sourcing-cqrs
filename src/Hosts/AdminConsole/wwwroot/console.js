// Keep the clipboard write inside the original user gesture, including on touch devices.
document.addEventListener("click", async event => {
    const button = event.target.closest("button[data-copy]");
    if (!button) return;
    const source = button.parentElement.querySelector("[data-copy-source]");
    const status = button.parentElement.querySelector('[role="status"]');
    try {
        await navigator.clipboard.writeText(source.textContent);
        status.textContent = "Copied";
    } catch {
        if (!source.isConnected) return;
        const range = document.createRange();
        range.selectNodeContents(source);
        const selection = window.getSelection();
        selection.removeAllRanges();
        selection.addRange(range);
        status.textContent = "Selected for copying";
    }
    window.clearTimeout(button.feedbackTimer);
    button.feedbackTimer = window.setTimeout(() => { status.textContent = ""; }, 2500);
});
