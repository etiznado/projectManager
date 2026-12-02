export function openWorkDialog(dialog) {
    if (!dialog?.isConnected || dialog.open) return;
    dialog.addEventListener('cancel', event => {
        event.preventDefault();
        dialog.querySelector('.modal-close')?.click();
    });
    dialog.showModal();
    dialog.querySelector('input:not([type="hidden"])')?.focus();
}

export function restoreWorkFocus(triggerId, fallbackId) {
    const trigger = document.getElementById(triggerId);
    if (trigger?.getClientRects().length) {
        trigger.focus();
    } else {
        if (fallbackId) document.getElementById(fallbackId)?.focus();
    }
}
