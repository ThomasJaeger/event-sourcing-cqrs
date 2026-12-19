// Native dialogs provide focus containment and make the rest of the workspace inert.
// The circuit still owns dismissal and all command handling.
customElements.define("workspace-dialog", class extends HTMLElement {
    connectedCallback() {
        queueMicrotask(() => {
            if (!this.isConnected) return;
            const dialog = this.querySelector("dialog");
            this.opener = document.activeElement;
            dialog.addEventListener("cancel", event => {
                event.preventDefault();
                dialog.querySelector("[data-dismiss]").click();
            });
            dialog.showModal();
        });
    }

    disconnectedCallback() {
        if (this.opener?.isConnected) this.opener.focus({ preventScroll: true });
    }
});
