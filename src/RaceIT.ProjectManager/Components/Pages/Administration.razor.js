export function openActivityEdit(dialog) {
    if (!dialog?.isConnected || dialog.open) return;
    // Blazor handles Escape so cancellation also refreshes the activity list.
    dialog.addEventListener('cancel', event => event.preventDefault());
    dialog.showModal();
}
