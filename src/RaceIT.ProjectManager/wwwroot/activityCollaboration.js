const dropHandlers = new WeakMap();

export function attachDrop(panel) {
    const popup = panel.closest('[role="dialog"]');
    if (!popup) return;

    const containsFiles = (event) => event.dataTransfer?.types.includes("Files");
    const onDragOver = (event) => {
        if (!containsFiles(event)) return;
        event.preventDefault();
        event.dataTransfer.dropEffect = "copy";
    };

    const onDrop = (event) => {
        if (!containsFiles(event)) return;
        event.preventDefault();
        event.stopPropagation();

        const input = panel.querySelector("#activity-photo-input");
        if (!input || input.disabled || !event.dataTransfer.files.length) return;
        popup.querySelector("#activity-collaboration-tab").click();
        input.files = event.dataTransfer.files;
        input.dispatchEvent(new Event("change", { bubbles: true }));
    };

    popup.addEventListener("dragover", onDragOver);
    popup.addEventListener("drop", onDrop);
    dropHandlers.set(panel, () => {
        popup.removeEventListener("dragover", onDragOver);
        popup.removeEventListener("drop", onDrop);
    });
}

export function detachDrop(panel) {
    dropHandlers.get(panel)?.();
    dropHandlers.delete(panel);
}

export function showPhoto(dialog) {
    if (!dialog?.isConnected || dialog.closest("[hidden]")) return false;
    if (dialog.open) return true;
    const dismiss = () => dialog.querySelector(".modal-close")?.click();
    dialog.oncancel = (event) => {
        event.preventDefault();
        dismiss();
    };
    dialog.onclick = (event) => {
        if (event.target !== dialog) return;
        const rect = dialog.getBoundingClientRect();
        if (event.clientX < rect.left || event.clientX > rect.right ||
            event.clientY < rect.top || event.clientY > rect.bottom) dismiss();
    };
    dialog.showModal();
    return true;
}

export function closePhoto(dialog) {
    dialog.close();
}

export function focusSource(id) {
    document.getElementById(id)?.focus();
}