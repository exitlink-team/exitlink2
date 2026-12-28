/* ExitLink 站内 AI 浮窗：拖动、贴边收起、展开动画。
   位置记在 localStorage，刷新/切页都还在原地。 */
window.exitlinkAi = (() => {
    const POS_KEY = 'exitlink.ai.pos';
    const IDLE_MS = 60000;          // 1 分钟没动 → 自己缩到边上
    let panel = null;
    let handle = null;
    let idleTimer = null;
    let dragging = false;
    let docked = false;
    let move = null;

    function clamp(x, y, w, h) {
        const maxX = Math.max(8, window.innerWidth - w - 8);
        const maxY = Math.max(8, window.innerHeight - h - 8);
        return [Math.min(Math.max(8, x), maxX), Math.min(Math.max(8, y), maxY)];
    }

    function place(x, y) {
        if (!panel) return;
        panel.style.left = x + 'px';
        panel.style.top = y + 'px';
        panel.style.right = 'auto';
        panel.style.bottom = 'auto';
    }

    function save() {
        if (!panel) return;
        const r = panel.getBoundingClientRect();
        try {
            localStorage.setItem(POS_KEY, JSON.stringify({ x: Math.round(r.left), y: Math.round(r.top) }));
        } catch (e) { /* 无痕模式忽略 */ }
    }

    function restore() {
        if (!panel) return;
        let p = null;
        try { p = JSON.parse(localStorage.getItem(POS_KEY) || 'null'); } catch (e) { p = null; }
        if (!p || typeof p.x !== 'number') return;
        const r = panel.getBoundingClientRect();
        const [x, y] = clamp(p.x, p.y, r.width || 404, r.height || 400);
        place(x, y);
    }

    function resetIdle() {
        if (!panel) return;
        clearTimeout(idleTimer);
        idleTimer = setTimeout(dock, IDLE_MS);
    }

    function dock() {
        if (!panel || docked || dragging) return;
        docked = true;
        // 先贴到最近的左右边，再缩成球
        const r = panel.getBoundingClientRect();
        const gap = 14;
        // 统一收到右侧（左侧被导航栏占着）
        const x = window.innerWidth - 56 - gap;
        const y = Math.min(Math.max(gap, r.top), window.innerHeight - 56 - gap);
        place(x, y);
        panel.classList.add('is-docked');
        panel.setAttribute('data-docked', '1');
    }

    function undock() {
        if (!panel) return;
        docked = false;
        panel.classList.remove('is-docked');
        panel.removeAttribute('data-docked');
        resetIdle();
    }

    function attach(panelEl, handleEl) {
        panel = panelEl;
        handle = handleEl;
        if (!panel || !handle) return;
        if (panel.dataset.aiBound === '1') { resetIdle(); return; }
        panel.dataset.aiBound = '1';

        restore();
        if (panel.classList.contains('is-docked')) { docked = true; }

        // 点收起成的小球 → 展开
        panel.addEventListener('click', (e) => {
            if (panel.classList.contains('is-docked')) {
                e.preventDefault();
                e.stopPropagation();
                undock();
            }
        }, true);

        handle.addEventListener('pointerdown', (e) => {
            if (e.button !== 0) return;
            if (e.target.closest('button')) return;
            if (panel.classList.contains('is-docked')) { undock(); return; }
            const r = panel.getBoundingClientRect();
            dragging = true;
            move = { sx: e.clientX, sy: e.clientY, ox: r.left, oy: r.top, w: r.width, h: r.height };
            panel.classList.add('is-dragging');
            try { handle.setPointerCapture(e.pointerId); } catch (err) { }
            e.preventDefault();
        });

        handle.addEventListener('pointermove', (e) => {
            if (!dragging || !move) return;
            const [x, y] = clamp(move.ox + (e.clientX - move.sx), move.oy + (e.clientY - move.sy), move.w, move.h);
            place(x, y);
        });

        const stop = () => {
            if (!dragging) return;
            dragging = false;
            move = null;
            panel.classList.remove('is-dragging');
            save();
            resetIdle();
        };
        handle.addEventListener('pointerup', stop);
        handle.addEventListener('pointercancel', stop);
        window.addEventListener('resize', () => {
            if (!panel) return;
            const r = panel.getBoundingClientRect();
            const [x, y] = clamp(r.left, r.top, r.width, r.height);
            place(x, y);
        });

        resetIdle();
    }

    function detach() {
        clearTimeout(idleTimer);
        panel = null;
        handle = null;
        dragging = false;
        docked = false;
    }

    function nudge() {
        if (!panel || docked) return;
        resetIdle();
    }

    return { attach, detach, nudge, dock, undock };
})();
