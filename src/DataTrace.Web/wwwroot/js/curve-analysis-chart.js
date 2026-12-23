const attached = new WeakMap();

function clamp(value, min, max) {
    return Math.min(max, Math.max(min, value));
}

function plotMetrics(svg) {
    const left = parseFloat(svg.dataset.plotLeft || '62');
    const width = parseFloat(svg.dataset.plotWidth || '900');
    return { left, width };
}

function ratioFromEvent(svg, event) {
    const { left, width } = plotMetrics(svg);
    if (!svg.getScreenCTM) {
        return 0;
    }
    const point = svg.createSVGPoint();
    point.x = event.clientX;
    point.y = event.clientY;
    const local = point.matrixTransform(svg.getScreenCTM().inverse());
    return clamp((local.x - left) / width, 0, 1);
}

function handlePosition(svg, handleName) {
    const { left, width } = plotMetrics(svg);
    const handle = svg.querySelector(`[data-handle="${handleName}"]`);
    if (!handle) {
        return handleName === 'start' ? 0 : 1;
    }
    const x = parseFloat(handle.getAttribute('x') || '0') + parseFloat(handle.getAttribute('width') || '0') / 2;
    return clamp((x - left) / width, 0, 1);
}

export function attach(svg, dotNetRef) {
    detach(svg);
    let dragging = null;
    let dragStartRatio = 0;
    let moved = false;
    let windowStart = 0;
    let windowEnd = 1;

    const onPointerDown = event => {
        const target = event.target;
        const handle = target.closest ? target.closest('[data-handle]') : null;
        const windowBody = target.closest ? target.closest('[data-window]') : null;
        if (handle) {
            dragging = handle.getAttribute('data-handle') === 'start' ? 'start' : 'end';
        } else if (windowBody) {
            dragging = 'move';
        } else {
            return;
        }

        const ratio = ratioFromEvent(svg, event);
        dragStartRatio = ratio;
        windowStart = handlePosition(svg, 'start');
        windowEnd = handlePosition(svg, 'end');
        moved = false;
        svg.setPointerCapture?.(event.pointerId);
        event.preventDefault();
        event.stopPropagation();
    };

    const onPointerMove = event => {
        if (!dragging) {
            return;
        }
        const ratio = ratioFromEvent(svg, event);
        if (Math.abs(ratio - dragStartRatio) > 0.002) {
            moved = true;
        }
        if (dragging === 'start' && dotNetRef) {
            dotNetRef.invokeMethodAsync('HandleJsWindowChanged', clamp(Math.min(ratio, windowEnd - 0.01), 0, 0.99), windowEnd);
        } else if (dragging === 'end' && dotNetRef) {
            dotNetRef.invokeMethodAsync('HandleJsWindowChanged', windowStart, clamp(Math.max(ratio, windowStart + 0.01), 0.01, 1));
        } else if (dragging === 'move' && dotNetRef) {
            const delta = ratio - dragStartRatio;
            const span = Math.max(0.01, windowEnd - windowStart);
            const start = clamp(windowStart + delta, 0, 1 - span);
            dotNetRef.invokeMethodAsync('HandleJsWindowChanged', start, start + span);
        }
        event.preventDefault();
    };

    const onPointerUp = event => {
        if (!dragging) {
            return;
        }
        dragging = null;
        svg.releasePointerCapture?.(event.pointerId);
    };

    const onClick = event => {
        if (moved) {
            moved = false;
            return;
        }
        const target = event.target;
        if (target.closest && (target.closest('[data-handle]') || target.closest('[data-window]'))) {
            return;
        }
        const ratio = ratioFromEvent(svg, event);
        dotNetRef.invokeMethodAsync('HandleJsMeasure', ratio);
    };

    const onWheel = event => {
        const ratio = ratioFromEvent(svg, event);
        const factor = event.deltaY < 0 ? 0.8 : 1.25;
        dotNetRef.invokeMethodAsync('HandleJsWheelZoom', ratio, factor);
        event.preventDefault();
    };

    svg.addEventListener('pointerdown', onPointerDown);
    svg.addEventListener('pointermove', onPointerMove);
    svg.addEventListener('pointerup', onPointerUp);
    svg.addEventListener('pointercancel', onPointerUp);
    svg.addEventListener('click', onClick);
    svg.addEventListener('wheel', onWheel, { passive: false });

    attached.set(svg, () => {
        svg.removeEventListener('pointerdown', onPointerDown);
        svg.removeEventListener('pointermove', onPointerMove);
        svg.removeEventListener('pointerup', onPointerUp);
        svg.removeEventListener('pointercancel', onPointerUp);
        svg.removeEventListener('click', onClick);
        svg.removeEventListener('wheel', onWheel);
    });
}

export function detach(svg) {
    const cleanup = attached.get(svg);
    if (cleanup) {
        cleanup();
        attached.delete(svg);
    }
}
