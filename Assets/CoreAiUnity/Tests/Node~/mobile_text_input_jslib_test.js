const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

function setup(onCanvasTouch = () => 0, hasPopover = true) {
    const listeners = {};
    const doneListeners = {};
    const events = { addEventListener() {}, removeEventListener() {} };
    const viewportListeners = {};
    let trusted = false;
    let written;
    function element(tag, callbacks) {
        const attributes = new Map();
        const node = {
            style: {}, tagName: tag, children: [],
            appendChild(child) { child.parentElement = this; this.children.push(child); },
            setAttribute(name, value) { attributes.set(name, value); },
            hasAttribute(name) { return attributes.has(name); },
            removeAttribute(name) { attributes.delete(name); },
            addEventListener(name, callback) { callbacks[name] = callback; },
            focus() { if (trusted) document.activeElement = this; },
            remove() { this.removed = true; }
        };
        if (hasPopover) {
            node.showPopover = function () { this.inTopLayer = true; };
            node.hidePopover = function () { this.inTopLayer = false; };
        }
        return node;
    }
    const field = element('INPUT', listeners);
    const overlay = element('DIV', {});
    const done = element('BUTTON', doneListeners);
    const host = { appendChild(element) { element.parentElement = this; } };
    const body = { appendChild: host.appendChild };
    const document = {
        activeElement: null, createElement: tag => tag === 'div' ? overlay : tag === 'button' ? done : field,
        body, fullscreenElement: host,
        addEventListener(name, callback) { listeners[name] = callback; },
        removeEventListener(name) { delete listeners[name]; }
    };
    const library = {};
    const viewport = {
        width: 375, height: 375, scale: 1, offsetTop: 0,
        addEventListener(name, callback) { viewportListeners[name] = callback; },
        removeEventListener(name) { delete viewportListeners[name]; }
    };
    const canvas = {
        ...host, parentElement: host,
        requestFullscreen() { document.fullscreenElement = this; },
        getBoundingClientRect: () => ({ left: 0, top: 0, width: 375, height: 667 })
    };
    host.requestFullscreen = canvas.requestFullscreen;
    const global = {
        LibraryManager: { library }, mergeInto: Object.assign, document,
        navigator: { maxTouchPoints: 1 },
        window: { ...events, visualViewport: viewport },
        Module: { canvas }, HTMLElement: { prototype: hasPopover ? { showPopover() {} } : {} },
        UTF8ToString: () => '',
        lengthBytesUTF8: Buffer.byteLength,
        stringToUTF8: (value, address, capacity) => { written = { value, address, capacity }; },
        _malloc: () => 17, _free() {}, onCanvasTouch
    };
    vm.runInNewContext(fs.readFileSync(path.join(__dirname,
        '../../Runtime/Plugins/WebGL/CoreAiMobileTextInput.jslib'), 'utf8')
        .replace("{{{ makeDynCall('iffi', 'callback') }}}", 'onCanvasTouch'), global);
    global.CoreAiMobileText = library.$CoreAiMobileText;
    return { library, field, overlay, done, canvas, host, body, document, listeners, doneListeners, viewport, viewportListeners,
        trust: () => { trusted = true; }, written: () => written };
}

test('a trusted tap retries focus, and Escape preserves the final literal text', () => {
    const { library, field, overlay, host, body, document, listeners, trust, written } = setup();
    library.CoreAiMobileTextOpen(1, false, false, 100);
    assert.equal(overlay.parentElement, host);
    assert.equal(field.parentElement, overlay);
    library.CoreAiMobileTextPlace(0.1, 0.8, 0.8, 0.05);
    assert.equal(document.activeElement, null);
    assert.equal(overlay.style.top, '331px');
    trust();
    listeners.pointerdown();
    assert.equal(document.activeElement, field);
    document.fullscreenElement = null;
    listeners.fullscreenchange();
    assert.equal(overlay.parentElement, body);
    assert.equal(document.activeElement, field);
    const lastEdit = '<b>La caf\u00e9</b>';
    field.value = lastEdit;
    listeners.input();
    listeners.keydown({ key: 'Escape', isComposing: false, stopPropagation() {}, preventDefault() {} });
    assert.equal(library.CoreAiMobileTextPoll(), 9);
    library.CoreAiMobileTextRead();
    assert.deepEqual(written(), { value: lastEdit, address: 17, capacity: Buffer.byteLength(lastEdit) + 1 });
    library.CoreAiMobileTextClose();
    assert.equal(overlay.removed, true);
    assert.equal(listeners.fullscreenchange, undefined);
});

test('the trusted release on the canvas opens and focuses the field within the first tap', () => {
    let seen;
    const fixture = setup((x, y, phase) => {
        if (phase === 0) return 1;
        seen = [x, y];
        fixture.library.CoreAiMobileTextOpen(1, false, false, 100);
        return 1;
    });
    const { library, field, canvas, document, listeners, trust } = fixture;
    library.CoreAiMobileTextWatch(1);
    listeners.pointerup({ isTrusted: false, pointerType: 'touch', target: canvas });
    assert.equal(seen, undefined);
    trust();
    let prevented = false;
    const tap = {
        isTrusted: true, pointerType: 'touch', pointerId: 1, target: canvas, clientX: 187.5, clientY: 333.5,
        preventDefault() { prevented = true; }
    };
    listeners.pointerdown(tap);
    assert.equal(document.activeElement, null);
    listeners.pointerup(tap);
    assert.deepEqual(seen, [0.5, 0.5]);
    assert.equal(document.activeElement, field);
    assert.equal(prevented, true);
    library.CoreAiMobileTextClose();
    library.CoreAiMobileTextWatch(0);
    assert.equal(listeners.pointerup, undefined);
});

test('a drag onto or away from a text field does not open the keyboard', () => {
    let opened = false;
    const { library, canvas, listeners } = setup((x, _, phase) => {
        if (phase === 0) return x > 0.5 ? 1 : 0;
        opened = true;
        return 0;
    });
    library.CoreAiMobileTextWatch(1);
    const touch = { isTrusted: true, pointerType: 'touch', pointerId: 1, target: canvas, clientY: 100 };
    listeners.pointerdown({ ...touch, clientX: 80 });
    listeners.pointerup({ ...touch, clientX: 250 });
    assert.equal(opened, false);
    listeners.pointerdown({ ...touch, clientX: 250 });
    listeners.pointermove({ ...touch, clientX: 100 });
    listeners.pointerup({ ...touch, clientX: 250 });
    assert.equal(opened, false);
    library.CoreAiMobileTextWatch(0);
});

test('viewport recovery closes the focused editor and Tab is returned to Toolkit in both directions', () => {
    const { library, document, field, listeners, viewport, viewportListeners, trust } = setup();
    library.CoreAiMobileTextOpen(1, false, false, 100);
    trust();
    listeners.pointerdown();
    assert.equal(document.activeElement, field);
    viewport.height = 210;
    viewportListeners.resize();
    assert.equal(library.CoreAiMobileTextPoll(), 0);
    viewport.height = 375;
    viewportListeners.resize();
    assert.equal(document.activeElement, field);
    assert.equal(library.CoreAiMobileTextPoll(), 5);
    for (const shiftKey of [false, true]) {
        let prevented = false;
        listeners.keydown({
            key: 'Tab', shiftKey, stopPropagation() {}, preventDefault() { prevented = true; }
        });
        assert.equal(prevented, true);
        assert.equal(library.CoreAiMobileTextPoll(), shiftKey ? 33 : 17);
    }
    library.CoreAiMobileTextClose();
    assert.equal(viewportListeners.resize, undefined);
});

test('canvas fullscreen keeps the editor in the browser top layer', () => {
    const { library, canvas, body, document, overlay, listeners } = setup();
    document.fullscreenElement = canvas;
    library.CoreAiMobileTextOpen(1, false, false, 100);
    assert.equal(overlay.parentElement, body);
    assert.equal(overlay.inTopLayer, true);
    document.fullscreenElement = null;
    listeners.fullscreenchange();
    assert.equal(overlay.parentElement, body);
    assert.equal(overlay.inTopLayer, false);
    library.CoreAiMobileTextClose();
});

test('fullscreen without Popover keeps the overlay visible and focuses on the first tap', () => {
    const fixture = setup((x, y, phase) => {
        if (phase === 1) fixture.library.CoreAiMobileTextOpen(1, false, false, 100);
        return 1;
    }, false);
    const { library, canvas, host, document, field, overlay, listeners, trust } = fixture;
    const requestFullscreen = canvas.requestFullscreen;
    library.CoreAiMobileTextWatch(1);
    canvas.requestFullscreen();
    assert.equal(document.fullscreenElement, host);
    trust();
    const tap = { isTrusted: true, pointerType: 'touch', pointerId: 1, target: canvas,
        clientX: 150, clientY: 200, preventDefault() {} };
    listeners.pointerdown(tap);
    listeners.pointerup(tap);
    assert.equal(overlay.parentElement, document.fullscreenElement);
    assert.equal(document.activeElement, field);
    assert.equal(library.CoreAiMobileTextPoll(), 0);
    library.CoreAiMobileTextClose();
    library.CoreAiMobileTextWatch(0);
    assert.equal(canvas.requestFullscreen, requestFullscreen);
});

test('Done commits the final edit and closes without viewport resize or field blur', () => {
    const { library, field, overlay, done, doneListeners, document, trust, written } = setup();
    trust();
    library.CoreAiMobileTextOpen(1, false, true, 100);
    library.CoreAiMobileTextPlace(0, 0, 0.4, 0.1);
    assert.equal(done.textContent, 'Done');
    assert.equal(done.parentElement, overlay);
    assert.equal(document.activeElement, field);
    field.value = 'final multiline\nedit';
    doneListeners.pointerdown({ preventDefault() {} });
    doneListeners.click();
    assert.equal(library.CoreAiMobileTextPoll(), 5);
    library.CoreAiMobileTextRead();
    assert.equal(written().value, 'final multiline\nedit');
    library.CoreAiMobileTextClose();
    assert.equal(overlay.removed, true);
});
