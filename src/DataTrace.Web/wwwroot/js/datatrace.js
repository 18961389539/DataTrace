// DataTrace 前端小工具。避免使用 eval，便于日后启用 CSP。
// mime 可选：报表 PDF 传 application/pdf；历史调用不传，默认还是 text/csv（带 BOM 的 UTF-8）。
window.dtDownload = function (fileName, contentBase64, mime) {
    var binary = atob(contentBase64);
    var bytes = new Uint8Array(binary.length);
    for (var i = 0; i < binary.length; i++) {
        bytes[i] = binary.charCodeAt(i);
    }

    var blob = new Blob([bytes], { type: mime || 'text/csv;charset=utf-8' });
    var url = URL.createObjectURL(blob);
    var link = document.createElement('a');
    link.href = url;
    link.download = fileName;
    link.style.display = 'none';
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
    setTimeout(function () { URL.revokeObjectURL(url); }, 1000);
};

// Download large exports over HTTP, keeping the CSV out of Blazor's SignalR payloads.
window.dtDownloadUrl = async function (fileName, url) {
    var response = await fetch(url, { credentials: 'same-origin' });
    if (!response.ok || !response.headers.get('content-type')?.includes('text/csv')) {
        throw new Error('下载请求失败 (' + response.status + ')');
    }

    var blob = await response.blob();
    var url = URL.createObjectURL(blob);
    var link = document.createElement('a');
    link.href = url;
    link.download = fileName;
    link.style.display = 'none';
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
    setTimeout(function () { URL.revokeObjectURL(url); }, 1000);
};

// 大文件（按月分包 ZIP）直接交给浏览器原生下载流式落盘，不经过 Blazor 电路或 fetch 整包载入内存。
window.dtDownloadFile = function (fileName, url) {
    var link = document.createElement('a');
    link.href = url;
    link.download = fileName;
    link.rel = 'noopener';
    link.style.display = 'none';
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
};

// 导航后把焦点移到页标题，读屏与键盘用户才知道页面换了。
// 标题本身不可聚焦，必须补 tabindex="-1" —— 框架的 FocusOnNavigate 就是这么做的，
// 少了这一步 el.focus() 是空操作，焦点会留在 body 上。
window.dtFocusPageTitle = function (selector) {
    var el = document.querySelector(selector);
    if (!el) {
        return;
    }

    if (!el.hasAttribute('tabindex')) {
        el.setAttribute('tabindex', '-1');
    }

    el.focus({ preventScroll: true });
};

document.addEventListener('click', function (event) {
    var link = event.target.closest('a.dt-skip-link');
    if (!link) {
        return;
    }

    var target = document.querySelector(link.hash);
    if (!target) {
        return;
    }

    event.preventDefault();
    history.pushState(null, '', link.hash);
    target.focus({ preventScroll: true });
    target.scrollIntoView({ block: 'start' });
});

// 复制文本到剪贴板，用于托盘码/流水号一键复制。
// 返回值必须可信：界面按它决定提示"已复制"还是"复制失败"，
// 而工控机通常走 http://局域网IP，非安全上下文下 navigator.clipboard 是不可用的。
// 单条记录/异常单打印：浏览器打印对话框，样式由 app.css 的 @media print 负责去掉导航与操作区。
window.dtPrint = function () {
    try {
        window.print();
        return true;
    } catch (error) {
        return false;
    }
};

window.dtCopy = async function (text) {    if (!text) { return false; }
    if (navigator.clipboard && window.isSecureContext) {
        try {
            await navigator.clipboard.writeText(text);
            return true;
        } catch (e) {
            return false;
        }
    }

    var area = document.createElement('textarea');
    area.value = text;
    area.style.position = 'fixed';
    area.style.opacity = '0';
    document.body.appendChild(area);
    area.select();
    var ok = false;
    try { ok = document.execCommand('copy'); } catch (e) { ok = false; }
    document.body.removeChild(area);
    return !!ok;
};

// 登录走原生 POST（登录发生在 SignalR 建立之前），Blazor 拦不住连点，
// 所以在提交那一刻自己把按钮锁掉。失败回跳后是全新页面，按钮会自动恢复可用。
(function () {
    function lock(form) {
        form.addEventListener('submit', function () {
            var btn = form.querySelector('button[type=submit]');
            if (!btn || btn.disabled) { return; }
            btn.disabled = true;
            btn.textContent = '登录中…';
        });
    }

    function lockAll() {
        var forms = document.querySelectorAll('form[action="/account/login"]');
        for (var i = 0; i < forms.length; i++) { lock(forms[i]); }
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', lockAll);
    } else {
        lockAll();
    }
})();

// 登录页密码显隐。登录走原生 POST（发生在 SignalR 建立之前），circuit 起来之前按钮也必须能用；
// 而首次交互渲染会把这段表单节点重建一遍，直接挂在按钮上的监听会丢。
// 所以监听委托在 document 上，按钮只认 data-dt-pass-toggle，状态只落在 aria-pressed（样式按它换眼睛图标）。
(function () {
    document.addEventListener('click', function (e) {
        var btn = e.target && e.target.closest && e.target.closest('[data-dt-pass-toggle]');
        if (!btn) { return; }

        var wrap = btn.closest('[data-dt-pass]');
        var input = wrap ? wrap.querySelector('input') : null;
        if (!input || (input.type !== 'password' && input.type !== 'text')) { return; }

        var show = input.type === 'password';
        input.type = show ? 'text' : 'password';
        btn.setAttribute('aria-pressed', show ? 'true' : 'false');
        btn.setAttribute('aria-label', show ? '隐藏密码' : '显示密码');
    });
})();


// 系统设置分区锚点滚动（平滑；缺失元素时静默）。
window.dtFocusValidation = async function (field) {
    await new Promise(function (resolve) { requestAnimationFrame(function () { requestAnimationFrame(resolve); }); });
    var root = Array.from(document.querySelectorAll('[data-dt-validation]'))
        .find(function (element) { return element.getAttribute('data-dt-validation') === field; });
    if (!root) return false;
    var input = root.matches('input,button,[tabindex]') ? root : root.querySelector('input,button,[tabindex]');
    if (!input) return false;
    root.scrollIntoView({ block: 'center', behavior: 'instant' });
    input.focus({ preventScroll: true });
    return document.activeElement === input;
};

window.dtScrollIntoView = function (id) {
    if (!id) { return false; }
    var el = document.getElementById(id);
    if (!el) { return false; }
    el.scrollIntoView({ behavior: 'smooth', block: 'start' });
    return true;
};

// 页面跳转后的焦点会被「跳到页标题」接管；扫码这类流程要等它落定后再把焦点放回输入框。
window.dtFocusSoon = function (selector, delay) {
    setTimeout(function () {
        var el = document.querySelector(selector);
        if (el) { el.focus({ preventScroll: true }); }
    }, delay || 150);
    return true;
};

// 大屏/车间模式：给 body 挂 class，偏好写入 localStorage；退出按钮始终由页面提供。

// Dashboard recent-collect collapse preference; same pattern as shop-floor. Default collapsed when unset.
window.dtQueryPresets = {
    get: function (account) {
        var stored = localStorage.getItem('dt-query-presets:' + account);
        if (!stored) return [];
        var presets = JSON.parse(stored);
        if (!Array.isArray(presets)) throw new Error('Invalid query presets');
        if (!presets.every(function (preset) {
            return preset && typeof preset.name === 'string' && typeof preset.url === 'string' && typeof preset.range === 'string';
        })) throw new Error('Invalid query preset fields');
        return presets;
    },
    set: function (account, presets) {
        try {
            localStorage.setItem('dt-query-presets:' + account, JSON.stringify(presets));
            return true;
        } catch (error) { return false; }
    }
};

window.dtIncidentDraft = {
    get: function (key) {
        try { return localStorage.getItem('dt-incident-draft:' + key); } catch (e) { return null; }
    },
    set: function (key, payload) {
        try {
            localStorage.setItem('dt-incident-draft:' + key, payload);
            return true;
        } catch (e) { return false; }
    },
    remove: function (key) {
        try { localStorage.removeItem('dt-incident-draft:' + key); return true; } catch (e) { return false; }
    }
};

window.dtRecentOpen = {
    key: 'dt-recent-open',
    get: function () {
        try { return localStorage.getItem(this.key) === '1'; } catch (e) { return false; }
    },
    set: function (on) {
        try { localStorage.setItem(this.key, on ? '1' : '0'); } catch (e) { }
        return !!on;
    }
};

// 看板「概览 / 详细监控」偏好：换班或刷新后保持上次选择，别每次都回到概览。
window.dtDashboardView = {
    key: 'dt-dashboard-detail',
    get: function () {
        try { return localStorage.getItem(this.key) === '1'; } catch (e) { return false; }
    },
    set: function (on) {
        try { localStorage.setItem(this.key, on ? '1' : '0'); } catch (e) { }
        return !!on;
    }
};

window.dtAbnormalFirst = {
    key: 'dt-dashboard-abnormal-first',
    get: function () {
        try { return localStorage.getItem(this.key) === '1'; } catch (e) { return false; }
    },
    set: function (on) {
        try { localStorage.setItem(this.key, on ? '1' : '0'); } catch (e) { }
        return !!on;
    }
};

// 审计日志页「存储位置与保留策略」的展开状态；默认折叠，与最近采集面板同一套路。
window.dtLogNotice = {
    key: 'dt-log-notice',
    get: function () {
        try { return localStorage.getItem(this.key) === '1'; } catch (e) { return false; }
    },
    set: function (on) {
        try { localStorage.setItem(this.key, on ? '1' : '0'); } catch (e) { }
        return !!on;
    }
};

window.dtQueryScroll = {
    key: 'dt-query-scroll',
    save: function (url) {
        var table = document.querySelector('.dt-query-results .mud-table-container');
        try {
            sessionStorage.setItem(this.key, JSON.stringify({ url: url, top: window.scrollY, table: table ? table.scrollTop : 0 }));
        } catch (error) { }
    },
    restore: function (url) {
        try {
            var state = JSON.parse(sessionStorage.getItem(this.key) || 'null');
            if (!state || state.url !== url) { return; }
            requestAnimationFrame(function () {
                var table = document.querySelector('.dt-query-results .mud-table-container');
                if (table) { table.scrollTop = state.table; }
                window.scrollTo(0, state.top);
            });
            sessionStorage.removeItem(this.key);
        } catch (error) { }
    }
};
document.addEventListener('click', function (event) {
    var link = event.target.closest && event.target.closest('.dt-query-results a[href*="/query/"]');
    if (!link) { return; }
    var table = link.closest('.dt-query-results');
    window.dtQueryScroll.save(table.getAttribute('data-dt-query-key'));
});

window.dtDrawer = {
    key: 'dt-drawer-open',
    // 与 MudDrawer Breakpoint.Md（960px）对齐。
    narrowMq: '(max-width: 959.98px)',
    get: function () {
        try {
            var stored = localStorage.getItem(this.key);
            if (stored === null) { return true; }
            return stored === '1';
        } catch (e) { return true; }
    },
    set: function (open) {
        try { localStorage.setItem(this.key, open ? '1' : '0'); } catch (e) { }
        return !!open;
    },
    isNarrow: function () {
        try { return window.matchMedia(this.narrowMq).matches; } catch (e) { return false; }
    }
};


window.dtDiagExpandHealthy = {
    key: 'dt-diag-expand-healthy',
    get: function () {
        try { return localStorage.getItem(this.key) === '1'; } catch (e) { return false; }
    },
    set: function (on) {
        try { localStorage.setItem(this.key, on ? '1' : '0'); } catch (e) { }
        return !!on;
    }
};

window.dtDiagOnlyIssues = {
    key: 'dt-diag-only-issues',
    // 默认开：扫一眼先看异常；用户关掉后记住。
    get: function () {
        try {
            var stored = localStorage.getItem(this.key);
            if (stored === null) { return true; }
            return stored === '1';
        } catch (e) { return true; }
    },
    set: function (on) {
        try { localStorage.setItem(this.key, on ? '1' : '0'); } catch (e) { }
        return !!on;
    }
};
window.dtShopFloor = {
    key: 'dt-shopfloor',
    get: function () {
        try { return localStorage.getItem(this.key) === '1'; } catch (e) { return false; }
    },
    set: function (on) {
        try { localStorage.setItem(this.key, on ? '1' : '0'); } catch (e) { }
        document.body.classList.toggle('dt-shopfloor', !!on);
        return !!on;
    }
};
(function () {
    try {
        if (window.dtShopFloor.get()) {
            document.body.classList.add('dt-shopfloor');
        }
    } catch (e) { }
})();

// 空闲锁定：25 分钟无操作由 .NET 组件提示，继续使用会重新计时；不确认则由组件提交退出表单。
window.dtIdle = (function () {
    var dotNet = null;
    var warnMs = 25 * 60 * 1000;
    var timer = null;
    var paused = false;
    var lastActivity = 0;
    var events = ['mousemove', 'mousedown', 'keydown', 'touchstart', 'wheel', 'scroll'];

    function clear() {
        if (timer) {
            clearTimeout(timer);
            timer = null;
        }
    }

    function schedule() {
        clear();
        if (!dotNet || paused) {
            return;
        }
        timer = setTimeout(function () {
            timer = null;
            paused = true;
            var ref = dotNet;
            if (ref) {
                ref.invokeMethodAsync('OnIdleWarning').catch(function () { });
            }
        }, warnMs);
    }

    function activity() {
        var now = Date.now();
        if (now - lastActivity < 1000) {
            return;
        }
        lastActivity = now;
        schedule();
    }

    return {
        start: function (ref, milliseconds) {
            dotNet = ref;
            warnMs = Math.max(1000, milliseconds || warnMs);
            paused = false;
            lastActivity = Date.now();
            events.forEach(function (name) { document.addEventListener(name, activity, { passive: true }); });
            schedule();
        },
        reset: function () {
            paused = false;
            lastActivity = Date.now();
            schedule();
        },
        stop: function () {
            events.forEach(function (name) { document.removeEventListener(name, activity, { passive: true }); });
            clear();
            paused = false;
            dotNet = null;
        },
        logout: function () {
            var form = document.getElementById('dt-idle-logout');
            if (form) {
                form.submit();
            }
        }
    };
})();

// 异常呼叫：方波短鸣，不依赖音频文件。浏览器未授权自动播放时，点「重新响铃」会在用户手势里恢复。
window.dtAlarm = (function () {
    var ctx = null;
    var timer = null;

    function beep() {
        var AudioCtx = window.AudioContext || window.webkitAudioContext;
        if (!AudioCtx) {
            return;
        }

        if (!ctx) {
            ctx = new AudioCtx();
        }

        if (ctx.state === 'suspended') {
            ctx.resume();
        }

        var osc = ctx.createOscillator();
        var gain = ctx.createGain();
        osc.type = 'square';
        osc.frequency.value = 880;
        gain.gain.setValueAtTime(0.0001, ctx.currentTime);
        gain.gain.exponentialRampToValueAtTime(0.08, ctx.currentTime + 0.02);
        gain.gain.exponentialRampToValueAtTime(0.0001, ctx.currentTime + 0.18);
        osc.connect(gain);
        gain.connect(ctx.destination);
        osc.start();
        osc.stop(ctx.currentTime + 0.2);
    }

    return {
        start: function () {
            if (timer) {
                return;
            }

            beep();
            timer = setInterval(beep, 1400);
        },
        stop: function () {
            if (!timer) {
                return;
            }

            clearInterval(timer);
            timer = null;
        }
    };
})();

// 页面可见性：切到后台时通知 .NET。
// 诊断页据此挂起按秒的轮询 —— 每个开着的标签页都在取数，没人看的时候不该继续占着服务端。
window.dtVisibility = (function () {
    var dotNetReference = null;

    function notify() {
        if (!dotNetReference) {
            return;
        }

        // 切页竞态（回调落到已释放的对象上）不该在控制台喧哗：出错了当没人订阅就是。
        dotNetReference.invokeMethodAsync('OnVisibilityChanged', document.hidden).catch(function () { });
    }

    document.addEventListener('visibilitychange', notify);

    return {
        initialize: function (reference) {
            dotNetReference = reference;
            // 打开时就在后台（新标签页、切走的旧页签）也要先报一次。
            notify();
        },
        dispose: function (reference) {
            if (dotNetReference === reference) {
                dotNetReference = null;
            }
        }
    };
})();

// 8.5 配置页：列出本机配置草稿的 key（去掉存储前缀），用于页面状态栏提示是否存在未发布草稿。
window.dtConfigDraftKeys = function () {
    var prefix = 'datatrace.config-draft.';
    var keys = [];
    try {
        for (var i = 0; i < localStorage.length; i++) {
            var key = localStorage.key(i);
            if (key && key.indexOf(prefix) === 0) {
                keys.push(key.substring(prefix.length));
            }
        }
    } catch (e) {
        return [];
    }
    return keys;
};

// 8.6 AI 助手全局快捷键：Ctrl+K / Cmd+K 切换抽屉，Esc 关闭抽屉。
window.dtAiShortcut = (function () {
    var handler = null;
    return {
        register: function (dotNetRef) {
            if (handler) {
                document.removeEventListener('keydown', handler);
            }
            handler = function (e) {
                if ((e.ctrlKey || e.metaKey) && e.key && e.key.toLowerCase() === 'k') {
                    e.preventDefault();
                    dotNetRef.invokeMethodAsync('OnAiShortcutToggle');
                } else if (e.key === 'Escape') {
                    dotNetRef.invokeMethodAsync('OnAiShortcutClose');
                }
            };
            document.addEventListener('keydown', handler);
        },
        unregister: function () {
            if (handler) {
                document.removeEventListener('keydown', handler);
                handler = null;
            }
        }
    };
})();

// 8.7 Deep Chat 开源 AI 问答控件桥接：同步页面上下文、历史消息与暗色主题。
window.dtDeepChat = {
    init: function (el, dotNetRef, options) {
        if (!el) return;
        var isDark = document.documentElement.classList.contains('dt-dark')
            || (window.dtTheme && window.dtTheme.get && window.dtTheme.get());

        el.__dtPageUri = options.pageUri || '/';
        el.__dtReasoningEffort = options.reasoningEffort || '';
        el.chatStyle = {
            width: '100%',
            height: '100%',
            border: 'none',
            backgroundColor: 'transparent'
        };
        el.connect = {
            url: '/api/ai/chat',
            method: 'POST',
            stream: true,
            credentials: 'same-origin'
        };
        el.requestInterceptor = function (details) {
            if (details && details.body) {
                if (typeof FormData !== 'undefined' && details.body instanceof FormData) {
                    details.body.set('pageUri', el.__dtPageUri || '/');
                    details.body.set('reasoningEffort', el.__dtReasoningEffort || '');
                } else if (typeof details.body === 'object') {
                    details.body.pageUri = el.__dtPageUri || '/';
                    details.body.reasoningEffort = el.__dtReasoningEffort || '';
                }
            }
            return details;
        };
        el.responseInterceptor = function (response) {
            if (response && (Array.isArray(response.charts) || Array.isArray(response.proposals)) && dotNetRef) {
                dotNetRef.invokeMethodAsync(
                    'OnAiExtras',
                    JSON.stringify(response.charts || []),
                    JSON.stringify(response.proposals || []));
            }
            return response;
        };
        el.textInput = {
            placeholder: { text: '问产线数据…（支持传图、语音，Enter 发送）' }
        };
        el.images = true;
        el.microphone = { button: { position: 'inside-right' } };
        el.introMessage = {
            text: options.introText || '你好！我是 DataTrace AI 助手，只读查询与分析产线数据。'
        };
        if (Array.isArray(options.history) && options.history.length > 0) {
            el.history = options.history.map(function (m) {
                return { role: m.role === 'user' ? 'user' : 'ai', text: m.text };
            });
        }
        el.messageStyles = {
            default: {
                shared: {
                    bubble: {
                        maxWidth: '92%',
                        borderRadius: '10px',
                        padding: '10px 14px',
                        fontSize: '14px',
                        lineHeight: '1.55'
                    }
                },
                user: {
                    bubble: {
                        backgroundColor: '#1976d2',
                        color: '#ffffff'
                    }
                },
                ai: {
                    bubble: {
                        backgroundColor: isDark ? '#1e293b' : '#f4f6f8',
                        color: isDark ? '#e2e8f0' : '#1e293b',
                        border: isDark ? '1px solid #334155' : '1px solid #e2e8f0'
                    }
                }
            }
        };
        el.auxiliaryStyle = isDark
            ? '::-webkit-scrollbar{width:6px}::-webkit-scrollbar-thumb{background:#475569;border-radius:3px} a{color:#60a5fa}'
            : '::-webkit-scrollbar{width:6px}::-webkit-scrollbar-thumb{background:#cbd5e1;border-radius:3px} a{color:#1976d2}';

        if (!el.__dtBound) {
            el.__dtBound = true;
            el.addEventListener('message', function (ev) {
                var detail = ev && ev.detail;
                if (!detail || !detail.message || detail.isHistory) return;
                var msg = detail.message;
                var role = msg.role === 'user' ? 'user' : 'assistant';
                if (msg.text && dotNetRef) {
                    dotNetRef.invokeMethodAsync('OnDeepChatMessage', role, msg.text);
                }
                window.dtDeepChat.scrollToBottom(el);
            });
        }
        setTimeout(function () { window.dtDeepChat.scrollToBottom(el); }, 80);
    },
    updateContext: function (el, pageUri, reasoningEffort) {
        if (!el) return;
        el.__dtPageUri = pageUri || '/';
        el.__dtReasoningEffort = reasoningEffort || '';
    },
    setHistory: function (el, history, introText) {
        if (!el) return;
        if (typeof el.clearMessages === 'function') {
            el.clearMessages(false);
        }
        el.introMessage = { text: introText || '' };
        if (Array.isArray(history) && history.length > 0) {
            el.history = history.map(function (m) {
                return { role: m.role === 'user' ? 'user' : 'ai', text: m.text };
            });
        } else {
            el.history = [];
        }
        setTimeout(function () { window.dtDeepChat.scrollToBottom(el); }, 80);
    },
    scrollToBottom: function (el) {
        if (!el || !el.shadowRoot) return;
        var box = el.shadowRoot.querySelector('#messages');
        if (box) {
            box.scrollTop = box.scrollHeight;
        }
    },
    stop: function (el) {
        if (!el || !el.shadowRoot) return;
        var btn = el.shadowRoot.querySelector('#submit-button');
        if (btn) {
            btn.click();
        }
    },
    submitText: function (el, text) {
        if (!el || !text) return;
        if (typeof el.submitUserMessage === 'function') {
            el.submitUserMessage({ text: text });
            setTimeout(function () { window.dtDeepChat.scrollToBottom(el); }, 80);
        }
    },
    clear: function (el) {
        if (!el) return;
        if (typeof el.clearMessages === 'function') {
            el.clearMessages(false);
        }
    }
};

// 8.8 AI 内嵌 ECharts 图表渲染：复用全局 echarts.min.js。
window.dtAiChart = {
    renderSingle: function (domId, spec) {
        if (!window.echarts || !spec) return;
        var dom = document.getElementById(domId);
        if (!dom) return;
        var isDark = document.documentElement.classList.contains('dt-dark')
            || (window.dtTheme && window.dtTheme.get && window.dtTheme.get());
        var textColor = isDark ? '#cbd5e1' : '#334155';
        var splitColor = isDark ? 'rgba(148,163,184,0.18)' : 'rgba(15,23,42,0.08)';
        var instance = window.echarts.getInstanceByDom(dom) || window.echarts.init(dom);
        var isBar = spec.chartType === 'bar';
        instance.setOption({
            backgroundColor: 'transparent',
            tooltip: { trigger: 'axis' },
            legend: {
                top: 2,
                textStyle: { color: textColor, fontSize: 11 }
            },
            grid: { left: 46, right: 18, top: 32, bottom: 30 },
            xAxis: {
                type: 'category',
                data: spec.labels || [],
                axisLabel: { color: textColor, fontSize: 10 }
            },
            yAxis: {
                type: 'value',
                name: spec.unit || '',
                nameTextStyle: { color: textColor, fontSize: 10 },
                axisLabel: { color: textColor, fontSize: 10 },
                splitLine: { lineStyle: { color: splitColor } }
            },
            series: (spec.series || []).map(function (s) {
                return {
                    name: s.name,
                    type: isBar ? 'bar' : 'line',
                    smooth: !isBar,
                    data: s.values || []
                };
            })
        }, true);
        instance.resize();
    },
    renderAll: function (specs) {
        if (!Array.isArray(specs)) return;
        specs.forEach(function (spec, idx) {
            window.dtAiChart.renderSingle('dt-ai-chart-' + idx, spec);
        });
    }
};
