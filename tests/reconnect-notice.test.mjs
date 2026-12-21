import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { setImmediate } from "node:timers/promises";
import { runInNewContext } from "node:vm";
import test from "node:test";

const script = readFileSync(new URL(
    "../src/RaceIT.ProjectManager/Components/Layout/ReconnectNotice.razor.js", import.meta.url), "utf8");

class Element extends EventTarget {
    attributes = new Set();
    parentElement = null;
    hidden = true;
    textContent = "";

    constructor(children = {}) {
        super();
        this.children = children;
    }

    querySelector(selector) { return this.children[selector]; }
    setAttribute(name) { this.attributes.add(name); }
    removeAttribute(name) { this.attributes.delete(name); }
    append(child) { child.parentElement = this; }
}

function setup({ reconnect = async () => true, resume = async () => false } = {}) {
    const status = new Element();
    const retry = new Element();
    const reload = new Element();
    const notice = new Element({ "[role=status]": status, "[data-action=retry]": retry, "[data-action=reload]": reload });
    const display = new Element({ ".connection-notice": notice });
    display.append(notice);
    const document = new EventTarget();
    const window = new EventTarget();
    const modals = [];
    document.visibilityState = "visible";
    document.getElementById = () => display;
    document.querySelectorAll = () => modals;
    let nextTimer = 0;
    let reloads = 0;
    const timers = new Map();

    runInNewContext(script, {
        document, window,
        Blazor: { start() {}, reconnect, resumeCircuit: resume },
        location: { reload: () => reloads++ },
        setTimeout: callback => {
            const id = ++nextTimer;
            timers.set(id, callback);
            return id;
        },
        clearTimeout: id => timers.delete(id)
    });

    return {
        display, notice, status, retry, reload, modals, window, timers,
        visible: () => notice.attributes.has("data-visible"),
        reloadCount: () => reloads,
        state: state => display.dispatchEvent(new CustomEvent("components-reconnect-state-changed", { detail: { state } })),
        changeVisibility: value => {
            document.visibilityState = value;
            document.dispatchEvent(new Event("visibilitychange"));
        },
        elapseGrace: () => {
            for (const [id, callback] of [...timers]) {
                timers.delete(id);
                callback();
            }
        }
    };
}

test("a background outage can recover entirely inside the foreground grace period", () => {
    const ui = setup();
    ui.state("show");
    const firstTimer = [...ui.timers.keys()];
    ui.state("retrying");
    assert.deepEqual([...ui.timers.keys()], firstTimer);
    ui.changeVisibility("hidden");
    assert.equal(ui.timers.size, 0);
    ui.elapseGrace();
    assert.equal(ui.visible(), false);

    ui.changeVisibility("visible");
    assert.equal(ui.timers.size, 1);
    ui.state("hide");
    ui.state("failed");
    ui.elapseGrace();
    assert.equal(ui.visible(), false);
    assert.equal(ui.reloadCount(), 0);
});

test("an unreachable server stays retryable, and only the explicit terminal action reloads", async () => {
    let connectionAttempts = 0;
    const ui = setup({
        reconnect: async () => {
            if (++connectionAttempts === 1) throw new Error("offline");
            return false;
        }
    });
    const modal = new Element();
    ui.modals.push(modal);
    ui.state("show");
    ui.elapseGrace();
    assert.equal(ui.notice.parentElement, modal);
    assert.equal(ui.status.textContent, "Reconectando…");
    ui.state("failed");
    assert.equal(ui.retry.hidden, false);
    ui.retry.dispatchEvent(new Event("click"));
    ui.window.dispatchEvent(new Event("online"));
    await setImmediate();
    assert.equal(connectionAttempts, 1);
    assert.equal(ui.retry.disabled, false);
    assert.equal(ui.retry.hidden, false);
    assert.equal(ui.reloadCount(), 0);

    ui.retry.dispatchEvent(new Event("click"));
    await setImmediate();
    assert.equal(ui.reload.hidden, false);
    assert.equal(ui.reloadCount(), 0);
    ui.reload.dispatchEvent(new Event("click"));
    assert.equal(ui.reloadCount(), 1);
});

test("retry resumes after a transport failure during resume", async () => {
    let connectionAttempts = 0;
    let resumeAttempts = 0;
    const ui = setup({
        reconnect: async () => {
            connectionAttempts++;
            return false;
        },
        resume: async () => {
            if (++resumeAttempts === 1) throw new Error("offline");
            return true;
        }
    });
    ui.state("show");
    ui.state("failed");
    ui.elapseGrace();
    ui.retry.dispatchEvent(new Event("click"));
    await setImmediate();
    ui.retry.dispatchEvent(new Event("click"));
    await setImmediate();
    assert.equal(connectionAttempts, 1);
    assert.equal(resumeAttempts, 2);
    assert.equal(ui.visible(), false);
    assert.equal(ui.reloadCount(), 0);
});

test("an obsolete manual result cannot overwrite a later outage", async () => {
    let finishRetry;
    const ui = setup({ reconnect: () => new Promise(resolve => { finishRetry = resolve; }) });
    ui.state("show");
    ui.state("failed");
    ui.elapseGrace();
    ui.retry.dispatchEvent(new Event("click"));
    ui.state("hide");
    ui.state("show");
    ui.elapseGrace();
    finishRetry(false);
    await setImmediate();
    assert.equal(ui.status.textContent, "Reconectando…");
    assert.equal(ui.reload.hidden, true);
    assert.equal(ui.reloadCount(), 0);
});
