const display = document.getElementById("components-reconnect-modal");
const notice = display.querySelector(".connection-notice");
const message = notice.querySelector("[role=status]");
const retryButton = notice.querySelector("[data-action=retry]");
const reloadButton = notice.querySelector("[data-action=reload]");
const foregroundGraceMilliseconds = 3000;

let outage;
let noticeTimer;

display.addEventListener("components-reconnect-state-changed", ({ detail }) => {
    switch (detail.state) {
        case "show":
            resetNotice();
            outage = { phase: "reconnecting", resume: false, recovering: false, shown: false };
            updateNotice();
            break;
        case "hide":
            resetNotice();
            break;
        case "failed":
        case "paused":
        case "resume-failed":
            if (outage) {
                outage.resume ||= detail.state !== "failed";
                outage.phase = "retry";
                updateNotice();
            }
            break;
        case "rejected":
            if (outage) {
                outage.phase = "reload";
                updateNotice();
            }
            break;
    }
});

retryButton.addEventListener("click", retry);
reloadButton.addEventListener("click", () => {
    if (outage?.phase === "reload") location.reload();
});
// A notice inside a work dialog must not trigger the dialog's backdrop click handler.
notice.addEventListener("click", event => event.stopPropagation());
document.addEventListener("close", () => {
    if (outage?.shown) placeNotice();
}, true);
document.addEventListener("visibilitychange", () => {
    if (document.visibilityState !== "visible") {
        cancelTimer();
        return;
    }
    updateNotice();
    retry();
});
window.addEventListener("online", () => {
    if (document.visibilityState === "visible") retry();
});

function cancelTimer() {
    clearTimeout(noticeTimer);
    noticeTimer = undefined;
}

function resetNotice() {
    cancelTimer();
    outage = undefined;
    notice.removeAttribute("data-visible");
    message.textContent = "";
    retryButton.hidden = true;
    reloadButton.hidden = true;
    display.append(notice);
}

function placeNotice() {
    // Native modals make the rest of the document inert, regardless of z-index.
    const modals = document.querySelectorAll("dialog:modal");
    const host = modals[modals.length - 1] ?? display;
    if (notice.parentElement !== host) host.append(notice);
}

function updateNotice() {
    if (!outage) return;
    if (!outage.shown) {
        if (noticeTimer !== undefined || document.visibilityState !== "visible") return;
        noticeTimer = setTimeout(() => {
            noticeTimer = undefined;
            if (document.visibilityState !== "visible") return;
            outage.shown = true;
            updateNotice();
        }, foregroundGraceMilliseconds);
        return;
    }

    placeNotice();
    notice.setAttribute("data-visible", "");
    retryButton.hidden = outage.phase !== "retry";
    retryButton.disabled = outage.recovering;
    reloadButton.hidden = outage.phase !== "reload";
    let text = "Reconectando…";
    if (outage.phase === "reload") text = "La sesión ya no se puede recuperar.";
    else if (outage.phase === "retry" && !outage.recovering) text = "No se pudo conectar con el servidor.";
    if (message.textContent !== text) message.textContent = text;
}

async function retry() {
    const current = outage;
    if (current?.phase !== "retry" || current.recovering) return;
    current.recovering = true;
    updateNotice();

    try {
        if (!current.resume && await Blazor.reconnect()) {
            if (outage === current) resetNotice();
            return;
        }
        if (outage !== current) return;

        // The transport may already be connected after a rejected reconnect.
        // If resuming throws, the next retry must resume rather than reconnect.
        current.resume = true;
        const resumed = await Blazor.resumeCircuit();
        if (outage !== current) return;
        if (resumed) resetNotice();
        else current.phase = "reload";
    } catch {
        // The server could not be reached. Keep the retry action available.
    } finally {
        current.recovering = false;
        if (outage === current) updateNotice();
    }
}

// Leave time to retry manually before the retained circuit expires.
Blazor.start({ circuit: { reconnectionOptions: { maxRetries: 12 } } });
