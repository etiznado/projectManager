export function watchOutsideClicks(accountId, callback) {
    function onClick(event) {
        const account = document.getElementById(accountId);
        const opening = account?.dataset.accountOpening;
        if (opening && !event.composedPath().includes(account)) {
            callback.invokeMethodAsync("DismissAccountFromOutsideAsync", opening).catch(() => {});
        }
    }

    document.addEventListener("click", onClick, { capture: true, passive: true });
    return {
        detach() { document.removeEventListener("click", onClick, true); }
    };
}
