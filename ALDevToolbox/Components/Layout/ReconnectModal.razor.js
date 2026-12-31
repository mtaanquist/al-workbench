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
            document.addEventListener("visibilitychange", resumeWhenVisible);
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

// The first attempt waits past the server's five-second pause budget, so it
// does not land on the process that is shutting down. The schedule then
// covers about two minutes of image pull and startup work; after that the
// dialog says the resume failed and leaves the Resume button to the user.
const resumeAttemptDelaysMs = [6000, 2000, 2000, 3000, 3000, 5000, 5000, 5000, 5000, 5000, 5000, 10000, 10000, 10000, 10000, 10000, 10000, 10000, 10000];
let autoResuming = false;

async function resumeWhenServerIsBack() {
    if (autoResuming) {
        return;
    }
    autoResuming = true;
    let refusedWhileReady = 0;
    try {
        for (const delay of resumeAttemptDelaysMs) {
            await new Promise(resolve => setTimeout(resolve, delay));
            // Resumed in the meantime, by the Resume button or another path.
            if (!reconnectModal?.open) {
                return;
            }
            if (!await serverIsReady()) {
                continue;
            }
            try {
                if (await Blazor.resumeCircuit()) {
                    reconnectModal?.close();
                    return;
                }
            } catch {
                continue;
            }
            // False can also mean the pause has not finished yet, so only a
            // second refusal from a ready server means the page is gone.
            if (++refusedWhileReady >= 2) {
                location.reload();
                return;
            }
        }
        reconnectModal?.classList.replace("components-reconnect-paused", "components-reconnect-resume-failed");
    } finally {
        autoResuming = false;
    }
}

async function serverIsReady() {
    try {
        const response = await fetch("/readyz", { cache: "no-store" });
        return response.ok;
    } catch {
        return false;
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

// Hidden tabs have their timers slowed down, so a tab brought back to the
// front tries again at once rather than waiting out its schedule.
function resumeWhenVisible() {
    if (!reconnectModal?.open) {
        document.removeEventListener("visibilitychange", resumeWhenVisible);
    } else if (document.visibilityState === "visible") {
        resumeWhenServerIsBack();
    }
}

async function retryWhenDocumentBecomesVisible() {
    if (document.visibilityState === "visible") {
        await retry();
    }
}
