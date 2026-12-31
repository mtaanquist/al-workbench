// Set up event handlers.
//
// The elements only exist on pages that render the reconnect modal, and this
// module is imported by the shell regardless, so every lookup is optional: a
// bare dereference would throw at import time and take the whole module - and
// with it the retry/resume handlers - down on any page without them.
const reconnectModal = document.getElementById("components-reconnect-modal");
reconnectModal?.addEventListener("components-reconnect-state-changed", handleReconnectStateChanged);

const retryButton = document.getElementById("components-reconnect-button");
retryButton?.addEventListener("click", retry);

const resumeButton = document.getElementById("components-resume-button");
resumeButton?.addEventListener("click", resume);

function handleReconnectStateChanged(event) {
    if (event.detail.state === "show") {
        reconnectModal?.showModal();
    } else if (event.detail.state === "hide") {
        reconnectModal?.close();
    } else if (event.detail.state === "failed") {
        document.addEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
    } else if (event.detail.state === "rejected") {
        location.reload();
    } else if (event.detail.state === "paused") {
        showModalIfClosed();
        // The server pauses every open page when it shuts down for a deploy
        // (CircuitShutdownPause). Keep trying to resume until the new
        // container answers, so the page carries on without a click.
        if (event.detail.remote) {
            resumeWhenServerIsBack();
        }
    } else if (event.detail.state === "resume-failed") {
        showModalIfClosed();
    }
}

function showModalIfClosed() {
    if (reconnectModal && !reconnectModal.open) {
        reconnectModal.showModal();
    }
}

// Two minutes covers an image pull and the startup work before /readyz;
// after that the Resume button is left for the user.
const resumeAttemptDelaysMs = [1000, 2000, 2000, 3000, 3000, 5000, 5000, 5000, 5000, 5000, 5000, 10000, 10000, 10000, 10000, 10000, 10000, 10000];
let autoResuming = false;

async function resumeWhenServerIsBack() {
    if (autoResuming) {
        return;
    }
    autoResuming = true;
    try {
        for (const delay of resumeAttemptDelaysMs) {
            await new Promise(resolve => setTimeout(resolve, delay));
            try {
                if (await Blazor.resumeCircuit()) {
                    reconnectModal?.close();
                } else {
                    // The server is back but no longer knows the page.
                    location.reload();
                }
                return;
            } catch {
                // Not back yet.
            }
        }
    } finally {
        autoResuming = false;
    }
}

async function retry() {
    document.removeEventListener("visibilitychange", retryWhenDocumentBecomesVisible);

    try {
        // Reconnect will asynchronously return:
        // - true to mean success
        // - false to mean we reached the server, but it rejected the connection (e.g., unknown circuit ID)
        // - exception to mean we didn't reach the server (this can be sync or async)
        const successful = await Blazor.reconnect();
        if (!successful) {
            // We have been able to reach the server, but the circuit is no longer available.
            // We'll reload the page so the user can continue using the app as quickly as possible.
            const resumeSuccessful = await Blazor.resumeCircuit();
            if (!resumeSuccessful) {
                location.reload();
            } else {
                reconnectModal?.close();
            }
        }
    } catch (err) {
        // We got an exception, server is currently unavailable
        document.addEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
    }
}

async function resume() {
    try {
        const successful = await Blazor.resumeCircuit();
        if (!successful) {
            location.reload();
        }
    } catch {
        reconnectModal?.classList.replace("components-reconnect-paused", "components-reconnect-resume-failed");
    }
}

async function retryWhenDocumentBecomesVisible() {
    if (document.visibilityState === "visible") {
        await retry();
    }
}
