let queueFocus = null;

document.addEventListener("focusin", (event) => {
    const row = event.target.closest?.(".queue-row");
    const board = row?.closest(".queue-board");
    queueFocus = row && board ? { row, board, id: row.dataset.queueId } : null;
});

document.addEventListener("pointerdown", (event) => {
    if (!event.target.closest?.(".queue-row")) queueFocus = null;
}, true);

window.addEventListener("blur", () => { queueFocus = null; });

// Queue rows use roving focus; selection stays unchanged until Enter, Space or a click.
document.addEventListener("keydown", (event) => {
    if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
    const board = event.target.closest?.(".queue-board");
    if (!board) return;

    if (event.key === "Escape") {
        const close = board.querySelector(".queue-close");
        if (!close) return;
        event.preventDefault();
        event.stopPropagation();
        close.click();
        return;
    }

    const row = event.target.closest?.(".queue-row");
    if (!row) return;
    const rows = [...board.querySelectorAll(".queue-row")];
    const index = rows.indexOf(row);
    if (index < 0) return;

    let next;
    switch (event.key) {
        case "ArrowDown": case "j": next = Math.min(index + 1, rows.length - 1); break;
        case "ArrowUp": case "k": next = Math.max(index - 1, 0); break;
        case "Home": next = 0; break;
        case "End": next = rows.length - 1; break;
        default: return;
    }
    event.preventDefault();
    event.stopPropagation();
    rows[next].focus();
    rows[next].scrollIntoView({ block: "nearest" });
});

document.addEventListener("click", (event) => {
    const close = event.target.closest?.(".queue-close");
    if (!close) return;
    const board = close.closest(".queue-board");
    const row = board?.querySelector('.queue-row[aria-pressed="true"]')
        ?? board?.querySelector(".queue-row");
    row?.focus();
    row?.scrollIntoView({ block: "nearest" });
}, true);

window.pistonQueue = {
    // A row can move between Waiting, Running and Finished during a render.
    restoreFocus(board) {
        if (!queueFocus || queueFocus.board !== board || queueFocus.row.isConnected) return;
        if (!board.isConnected || !document.hasFocus() || document.activeElement !== document.body) {
            queueFocus = null;
            return;
        }
        const replacement = [...board.querySelectorAll(".queue-row")]
            .find((candidate) => candidate.dataset.queueId === queueFocus.id)
            ?? board.querySelector(".queue-row");
        queueFocus = null;
        replacement?.focus();
        replacement?.scrollIntoView({ block: "nearest" });
    },
};
