mergeInto(LibraryManager.library, {
    $CoreAiMobileText: {
        field: null,
        overlay: null,
        flags: 0,
        bounds: null,
        viewportWidth: 0,
        viewportHeight: 0,
        keyboardSeen: false,
        touchRelease: null,
        touchStart: null,
        touchMove: null,
        touchCancel: null,
        restoreFullscreen: null,
        useFullscreenContainer: function (canvas) {
            var state = CoreAiMobileText;
            if (state.restoreFullscreen || typeof HTMLElement === 'undefined' ||
                typeof HTMLElement.prototype.showPopover === 'function' || !canvas || !canvas.parentElement) return;
            var methods = ['requestFullscreen', 'webkitRequestFullscreen'];
            var original = {};
            for (var i = 0; i < methods.length; i++) {
                (function (name) {
                    if (typeof canvas[name] !== 'function' || typeof canvas.parentElement[name] !== 'function') return;
                    original[name] = Object.getOwnPropertyDescriptor(canvas, name);
                    canvas[name] = function () { return canvas.parentElement[name].apply(canvas.parentElement, arguments); };
                })(methods[i]);
            }
            state.restoreFullscreen = function () {
                Object.keys(original).forEach(function (name) {
                    if (original[name]) Object.defineProperty(canvas, name, original[name]);
                    else delete canvas[name];
                });
                state.restoreFullscreen = null;
            };
        },
        viewportChanged: function () {
            var state = CoreAiMobileText;
            var viewport = window.visualViewport;
            if (viewport && (!viewport.scale || viewport.scale === 1)) {
                if (Math.abs(viewport.width - state.viewportWidth) > 24) {
                    state.viewportWidth = viewport.width;
                    state.viewportHeight = viewport.height;
                    state.keyboardSeen = false;
                } else if (state.viewportHeight - viewport.height > 100) {
                    state.keyboardSeen = true;
                } else if (state.keyboardSeen && state.viewportHeight - viewport.height < 50) {
                    state.flags |= 5;
                    state.keyboardSeen = false;
                }
            }
            state.place();
        },
        moveToFullscreenHost: function () {
            var state = CoreAiMobileText;
            var field = state.field, overlay = state.overlay;
            if (!overlay) return;
            var host = document.fullscreenElement || document.webkitFullscreenElement || document.body;
            var canvasFullscreen = host === Module.canvas;
            var usePopover = canvasFullscreen && typeof overlay.showPopover === 'function';
            if (usePopover) host = document.body;
            else if (canvasFullscreen) {
                // WHY: the children of a rendered canvas are fallback content and cannot display an overlay.
                host = Module.canvas.parentElement;
                var requestFullscreen = host && (host.requestFullscreen || host.webkitRequestFullscreen);
                if (!requestFullscreen) return;
                var request = requestFullscreen.call(host);
                if (request && request.catch) request.catch(function () {});
            }
            var wasFocused = document.activeElement === field;
            if (overlay.hasAttribute('popover')) {
                overlay.hidePopover();
                overlay.removeAttribute('popover');
            }
            if (overlay.parentElement !== host) {
                host.appendChild(overlay);
            }
            if (usePopover) {
                overlay.setAttribute('popover', 'manual');
                overlay.showPopover();
            }
            if (wasFocused) {
                field.focus({ preventScroll: true });
                if (document.activeElement === field) CoreAiMobileText.flags &= ~4;
            }
            CoreAiMobileText.place();
        },
        place: function () {
            var overlay = CoreAiMobileText.overlay;
            var bounds = CoreAiMobileText.bounds;
            if (!overlay || !bounds || !Module.canvas) return;
            var canvas = Module.canvas.getBoundingClientRect();
            var width = Math.min(canvas.width, Math.max(96, canvas.width * bounds[2]));
            var height = Math.max(44, canvas.height * bounds[3]);
            var top = canvas.top + canvas.height * bounds[1];
            var viewport = window.visualViewport;
            if (viewport) top = Math.max(viewport.offsetTop, Math.min(top, viewport.offsetTop + viewport.height - height));
            overlay.style.left = (canvas.left + Math.min(canvas.width * bounds[0], canvas.width - width)) + 'px';
            overlay.style.top = top + 'px';
            overlay.style.width = width + 'px';
            overlay.style.height = height + 'px';
        }
    },
    CoreAiMobileHasTouch: function () {
        return navigator.maxTouchPoints > 0 ? 1 : 0;
    },
    CoreAiMobileCanvasCssWidth: function () {
        return Module.canvas ? Module.canvas.getBoundingClientRect().width : 0;
    },
    CoreAiMobileTextWatch__deps: ['$CoreAiMobileText'],
    CoreAiMobileTextWatch: function (callback) {
        var state = CoreAiMobileText;
        if (state.touchRelease) {
            document.removeEventListener('pointerdown', state.touchStart, true);
            document.removeEventListener('pointermove', state.touchMove, true);
            document.removeEventListener('pointercancel', state.touchCancel, true);
            document.removeEventListener('pointerup', state.touchRelease, true);
        }
        state.touchStart = state.touchMove = state.touchCancel = state.touchRelease = null;
        if (!callback) {
            if (state.restoreFullscreen) state.restoreFullscreen();
            return;
        }
        state.useFullscreenContainer(Module.canvas);
        var pointer = null;
        var startX = 0, startY = 0;
        var dragged = false;
        function pick(event, phase) {
            if (!event.isTrusted || event.pointerType !== 'touch' || event.target !== Module.canvas) return;
            var bounds = Module.canvas.getBoundingClientRect();
            if (!bounds.width || !bounds.height) return;
            var x = (event.clientX - bounds.left) / bounds.width;
            var y = (event.clientY - bounds.top) / bounds.height;
            if (x < 0 || x > 1 || y < 0 || y > 1) return;
            return {{{ makeDynCall('iffi', 'callback') }}}(x, y, phase);
        }
        state.touchStart = function (event) {
            if (pointer !== null || !pick(event, 0)) return;
            pointer = event.pointerId;
            startX = event.clientX;
            startY = event.clientY;
            dragged = false;
        };
        state.touchMove = function (event) {
            if (event.pointerId !== pointer) return;
            var x = event.clientX - startX, y = event.clientY - startY;
            if (x * x + y * y > 100) dragged = true;
        };
        state.touchCancel = function (event) {
            if (event.pointerId === pointer) pointer = null;
        };
        state.touchRelease = function (event) {
            if (pointer === null || event.pointerId !== pointer) return;
            state.touchMove(event);
            pointer = null;
            if (!dragged && pick(event, 1) && state.field && !(state.flags & 4)) {
                state.field.focus({ preventScroll: true });
                event.preventDefault();
            }
        };
        document.addEventListener('pointerdown', state.touchStart, true);
        document.addEventListener('pointermove', state.touchMove, true);
        document.addEventListener('pointercancel', state.touchCancel, true);
        document.addEventListener('pointerup', state.touchRelease, true);
    },
    CoreAiMobileTextOpen__deps: ['$CoreAiMobileText'],
    CoreAiMobileTextOpen: function (value, password, multiline, maxLength) {
        var overlay = document.createElement('div');
        var field = document.createElement(multiline && !password ? 'textarea' : 'input');
        var done = document.createElement('button');
        if (field.tagName === 'INPUT') field.type = password ? 'password' : 'text';
        field.setAttribute('aria-label', 'Text entry');
        field.setAttribute('enterkeyhint', multiline ? 'enter' : 'done');
        field.autocomplete = 'off';
        if (maxLength >= 0) field.maxLength = maxLength;
        field.value = UTF8ToString(value);
        overlay.style.cssText = 'position:fixed;display:flex;gap:4px;z-index:2147483647;box-sizing:border-box;' +
            'inset:auto;margin:0;padding:0;border:0;background:transparent;';
        field.style.cssText = 'flex:1;min-width:0;box-sizing:border-box;font-size:16px;padding:6px;' +
            'color:white;background:#101c2d;border:1px solid #63acc1;border-radius:4px;';
        done.type = 'button';
        done.textContent = 'Done';
        done.style.cssText = 'min-width:44px;min-height:44px;padding:0 6px;font-size:16px;' +
            'color:white;background:#101c2d;border:1px solid #63acc1;border-radius:4px;';
        done.addEventListener('pointerdown', function (event) { event.preventDefault(); });
        done.addEventListener('click', function () { CoreAiMobileText.flags |= 5; });
        overlay.appendChild(field);
        overlay.appendChild(done);
        field.addEventListener('input', function () { CoreAiMobileText.flags |= 1; });
        field.addEventListener('pointerdown', function () {
            field.focus({ preventScroll: true });
        });
        field.addEventListener('pointerup', function () {
            field.focus({ preventScroll: true });
        });
        field.addEventListener('blur', function () { CoreAiMobileText.flags |= 4; });
        field.addEventListener('keydown', function (event) {
            event.stopPropagation();
            if (event.key === 'Escape' && !event.isComposing) {
                event.preventDefault();
                CoreAiMobileText.flags |= 9;
            } else if (event.key === 'Enter' && !event.isComposing && !multiline) {
                event.preventDefault();
                CoreAiMobileText.flags |= 3;
            } else if (event.key === 'Tab' && !event.isComposing) {
                event.preventDefault();
                CoreAiMobileText.flags |= event.shiftKey ? 33 : 17;
            }
        });
        field.addEventListener('keyup', function (event) { event.stopPropagation(); });
        CoreAiMobileText.field = field;
        CoreAiMobileText.overlay = overlay;
        CoreAiMobileText.flags = 0;
        var viewport = window.visualViewport;
        CoreAiMobileText.viewportWidth = viewport ? viewport.width : 0;
        CoreAiMobileText.viewportHeight = viewport ? viewport.height : 0;
        CoreAiMobileText.keyboardSeen = false;
        CoreAiMobileText.moveToFullscreenHost();
        document.addEventListener('fullscreenchange', CoreAiMobileText.moveToFullscreenHost);
        document.addEventListener('webkitfullscreenchange', CoreAiMobileText.moveToFullscreenHost);
        window.addEventListener('resize', CoreAiMobileText.place);
        if (window.visualViewport) {
            window.visualViewport.addEventListener('resize', CoreAiMobileText.viewportChanged);
            window.visualViewport.addEventListener('scroll', CoreAiMobileText.place);
        }
    },
    CoreAiMobileTextPlace__deps: ['$CoreAiMobileText'],
    CoreAiMobileTextPlace: function (x, y, width, height) {
        var field = CoreAiMobileText.field;
        if (!field) return;
        CoreAiMobileText.bounds = [x, y, width, height];
        CoreAiMobileText.place();
        if (document.activeElement !== field && CoreAiMobileText.flags === 0) {
            field.focus({ preventScroll: true });
        }
    },
    CoreAiMobileTextPoll__deps: ['$CoreAiMobileText'],
    CoreAiMobileTextPoll: function () {
        var state = CoreAiMobileText.flags;
        CoreAiMobileText.flags = 0;
        return state;
    },
    CoreAiMobileTextRead__deps: ['$CoreAiMobileText', 'malloc'],
    CoreAiMobileTextRead: function () {
        var value = CoreAiMobileText.field ? CoreAiMobileText.field.value : '';
        var capacity = lengthBytesUTF8(value) + 1;
        var result = _malloc(capacity);
        stringToUTF8(value, result, capacity);
        return result;
    },
    CoreAiMobileTextFree__deps: ['free'],
    CoreAiMobileTextFree: function (value) {
        _free(value);
    },
    CoreAiMobileTextClose__deps: ['$CoreAiMobileText'],
    CoreAiMobileTextClose: function () {
        if (CoreAiMobileText.overlay) CoreAiMobileText.overlay.remove();
        CoreAiMobileText.field = null;
        CoreAiMobileText.overlay = null;
        CoreAiMobileText.flags = 0;
        CoreAiMobileText.bounds = null;
        document.removeEventListener('fullscreenchange', CoreAiMobileText.moveToFullscreenHost);
        document.removeEventListener('webkitfullscreenchange', CoreAiMobileText.moveToFullscreenHost);
        window.removeEventListener('resize', CoreAiMobileText.place);
        if (window.visualViewport) {
            window.visualViewport.removeEventListener('resize', CoreAiMobileText.viewportChanged);
            window.visualViewport.removeEventListener('scroll', CoreAiMobileText.place);
        }
    }
});
