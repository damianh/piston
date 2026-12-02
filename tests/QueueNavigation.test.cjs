// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");
const vm = require("node:vm");

const script = fs.readFileSync(path.join(__dirname, "..", "src", "Piston.Web", "wwwroot", "js", "queue.js"), "utf8");

function fixture() {
    const listeners = {};
    const document = {
        body: {},
        hasFocus: () => true,
        addEventListener: (type, handler) => { listeners[type] = handler; },
    };
    document.activeElement = document.body;
    const window = { addEventListener: () => {} };
    vm.runInNewContext(script, { document, window });
    const calls = [];
    const rows = [0, 1, 2].map((id) => ({
        id,
        dataset: { queueId: `${id}` },
        isConnected: true,
        closest: (selector) => selector === ".queue-board" ? board : selector === ".queue-row" ? rows[id] : null,
        focus: () => calls.push(`focus:${id}`),
        scrollIntoView: () => calls.push(`scroll:${id}`),
    }));
    let selected = rows[1];
    let hasDetails = true;
    const close = {
        closest: (selector) => selector === ".queue-close" ? close : selector === ".queue-board" ? board : null,
        click: () => { listeners.click({ target: close }); calls.push("close"); },
    };
    const board = {
        isConnected: true,
        querySelectorAll: (selector) => selector === ".queue-row" ? rows : [],
        querySelector: (selector) => selector === ".queue-close" && hasDetails ? close
            : selector === '.queue-row[aria-pressed="true"]' ? selected
            : selector === ".queue-row" ? rows[0] : null,
    };
    function key(target, name, modifiers = {}) {
        const event = {
            target, key: name, ...modifiers,
            preventDefault: () => calls.push("prevent"),
            stopPropagation: () => calls.push("stop"),
        };
        listeners.keydown(event);
    }
    return {
        calls, rows, close, key, listeners, document, window, board,
        hideDetails: () => { hasDetails = false; },
        clearSelection: () => { selected = null; },
    };
}

test("queue navigation moves focus without selecting and respects boundaries", () => {
    const { calls, rows, key } = fixture();
    key(rows[1], "ArrowDown");
    key(rows[2], "j");
    key(rows[2], "k");
    key(rows[1], "Home");
    key(rows[0], "End");
    assert.deepEqual(calls, [
        "prevent", "stop", "focus:2", "scroll:2",
        "prevent", "stop", "focus:2", "scroll:2",
        "prevent", "stop", "focus:1", "scroll:1",
        "prevent", "stop", "focus:0", "scroll:0",
        "prevent", "stop", "focus:2", "scroll:2",
    ]);
});

test("unrelated and modified keys keep their normal behavior", () => {
    const { calls, rows, key } = fixture();
    key(rows[1], "Enter");
    key(rows[1], " ");
    key(rows[1], "j", { ctrlKey: true });
    key({ closest: () => null }, "ArrowDown");
    assert.deepEqual(calls, []);
});

test("closing details restores focus to the selected or first visible row", () => {
    const { calls, rows, close, key, hideDetails, clearSelection } = fixture();
    key(close, "Escape");
    assert.deepEqual(calls, ["prevent", "stop", "focus:1", "scroll:1", "close"]);
    calls.length = 0;
    clearSelection();
    close.click();
    assert.deepEqual(calls, ["focus:0", "scroll:0", "close"]);
    calls.length = 0;
    hideDetails();
    key(rows[0], "Escape");
    assert.deepEqual(calls, []);
});

test("a focused row keeps focus when it moves between queue sections", () => {
    const { calls, rows, listeners, board, document, window } = fixture();
    const old = rows[1];
    listeners.focusin({ target: old });
    old.isConnected = false;
    const replacement = {
        dataset: { queueId: "1" },
        focus: () => calls.push("focus:replacement"),
        scrollIntoView: () => calls.push("scroll:replacement"),
    };
    board.querySelectorAll = () => [rows[0], replacement, rows[2]];
    window.pistonQueue.restoreFocus(board);
    assert.deepEqual(calls, ["focus:replacement", "scroll:replacement"]);

    calls.length = 0;
    listeners.focusin({ target: rows[0] });
    document.activeElement = rows[2];
    rows[0].isConnected = false;
    window.pistonQueue.restoreFocus(board);
    assert.deepEqual(calls, []);
});
