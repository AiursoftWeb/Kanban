(() => {
    'use strict';

    const STORAGE_KEY = 'kanban.floatingAssistant.v1';
    const MAX_EXCEL_BYTES = 10 * 1024 * 1024;

    function resolveSameOriginUrl(rawUrl) {
        if (!rawUrl || typeof rawUrl !== 'string') return null;
        try {
            const parsed = new URL(rawUrl, window.location.origin);
            if (parsed.origin !== window.location.origin) return null;
            if (!['http:', 'https:'].includes(parsed.protocol)) return null;
            return parsed.href;
        } catch {
            return null;
        }
    }

    function sanitizeRenderedAssistantHtml(fragment) {
        for (const img of Array.from(fragment.querySelectorAll('img'))) {
            img.removeAttribute('srcset');
            img.removeAttribute('sizes');
            img.removeAttribute('ping');
            const safeSrc = resolveSameOriginUrl(img.getAttribute('src'));
            if (!safeSrc) {
                img.remove();
            } else {
                img.setAttribute('src', safeSrc);
                img.setAttribute('referrerpolicy', 'no-referrer');
                img.setAttribute('loading', 'lazy');
            }
        }

        for (const source of Array.from(fragment.querySelectorAll('source'))) {
            source.removeAttribute('srcset');
            const safeSrc = resolveSameOriginUrl(source.getAttribute('src'));
            if (!safeSrc) {
                source.remove();
            } else {
                source.setAttribute('src', safeSrc);
            }
        }

        for (const anchor of Array.from(fragment.querySelectorAll('a'))) {
            const rawHref = anchor.getAttribute('href');
            if (!rawHref) continue;
            try {
                const parsed = new URL(rawHref, window.location.origin);
                if (!['http:', 'https:'].includes(parsed.protocol)) {
                    anchor.removeAttribute('href');
                    anchor.removeAttribute('target');
                    anchor.removeAttribute('rel');
                    continue;
                }
                if (parsed.origin !== window.location.origin) {
                    anchor.setAttribute('href', parsed.href);
                    anchor.setAttribute('target', '_blank');
                    anchor.setAttribute('rel', 'noopener noreferrer nofollow');
                }
            } catch {
                anchor.removeAttribute('href');
                anchor.removeAttribute('target');
                anchor.removeAttribute('rel');
            }
        }
    }

    function renderMarkdownSafe(target, markdownText) {
        try {
            const renderFn = window.AiursoftMarkdownUi?.renderMarkdown;
            if (typeof renderFn !== 'function') throw new Error('Markdown renderer unavailable');
            const template = document.createElement('template');
            template.innerHTML = renderFn(markdownText || '');
            sanitizeRenderedAssistantHtml(template.content);
            target.style.whiteSpace = '';
            target.replaceChildren(template.content);
        } catch {
            target.style.whiteSpace = 'pre-wrap';
            target.textContent = markdownText || '';
        }
    }

    function formatRelativeTime(isoString) {
        if (!isoString) return '';
        const date = new Date(isoString);
        if (Number.isNaN(date.getTime())) return '';
        const diffSec = Math.max(0, Math.floor((Date.now() - date.getTime()) / 1000));
        if (diffSec < 60) return '<1m';
        const diffMin = Math.floor(diffSec / 60);
        if (diffMin < 60) return `${diffMin}m`;
        const diffHours = Math.floor(diffMin / 60);
        if (diffHours < 24) return `${diffHours}h`;
        const diffDays = Math.floor(diffHours / 24);
        if (diffDays < 30) return `${diffDays}d`;
        return date.toLocaleDateString();
    }

    function hasUnsavedPageEdits(pageKind) {
        if (document.querySelector('.modal.show')) {
            return true;
        }
        if (pageKind === 'card') {
            const descEdit = document.getElementById('descriptionEdit');
            if (descEdit && !descEdit.classList.contains('d-none')) {
                return true;
            }
            const titleInput = document.getElementById('titleInput');
            if (titleInput && !titleInput.classList.contains('d-none')) {
                return true;
            }
            const commentInput = document.getElementById('commentInput');
            if (commentInput && typeof commentInput.value === 'string' && commentInput.value.trim().length > 0) {
                return true;
            }
        }
        return false;
    }

    function initFloatingWidget(root) {
        const panel = document.getElementById('kanban-assistant-panel');
        const backdrop = document.getElementById('kanban-assistant-backdrop');
        const toggleBtn = document.getElementById('kanban-assistant-toggle');
        const minimizeBtn = document.getElementById('kanban-assistant-minimize');
        const expandBtn = document.getElementById('kanban-assistant-expand');
        const resetBtn = document.getElementById('kanban-assistant-new');
        const historyBtn = document.getElementById('kanban-assistant-history-btn');
        const historyBadge = document.getElementById('kanban-assistant-history-badge');
        const historyPopover = document.getElementById('kanban-assistant-history-popover');
        const historyListEl = document.getElementById('kanban-assistant-history-list');
        const historyEmptyEl = document.getElementById('kanban-assistant-history-empty');
        const viewport = document.getElementById('kanban-assistant-viewport');
        const welcome = document.getElementById('kanban-assistant-welcome');
        const messagesEl = document.getElementById('kanban-assistant-chat');
        const liveEl = document.getElementById('kanban-assistant-live');
        const statusEl = document.getElementById('kanban-assistant-status');
        const form = document.getElementById('kanban-assistant-form');
        const input = document.getElementById('kanban-assistant-input');
        const sendBtn = document.getElementById('kanban-assistant-send');
        const stopBtn = document.getElementById('kanban-assistant-cancel');
        const attachBtn = document.getElementById('kanban-assistant-attach');
        const excelInput = document.getElementById('kanban-assistant-excel-input');
        const fileChip = document.getElementById('kanban-assistant-file-chip');
        const fileNameEl = document.getElementById('kanban-assistant-file-name');
        const fileRemoveBtn = document.getElementById('kanban-assistant-file-remove');

        if (!panel || !toggleBtn || !form || !input || !sendBtn || !stopBtn || !messagesEl || !liveEl || !viewport) {
            return;
        }

        const tokenInput = form.querySelector('input[name="__RequestVerificationToken"]');
        const csrfToken = tokenInput ? tokenInput.value : '';
        const jsonHeaders = {
            'Content-Type': 'application/json',
            RequestVerificationToken: csrfToken
        };
        const csrfOnlyHeaders = {
            RequestVerificationToken: csrfToken
        };

        const pageBoardId = Number.parseInt(root.dataset.boardId || '0', 10) || 0;
        const pageKind = root.dataset.pageKind || 'workspace';

        let conversationId = null;
        let isOpen = false;
        let isExpanded = false;
        let historyOpen = false;
        let recentSessions = [];
        let busy = false;
        let uploadingExcel = false;
        let decidingAdvice = false;
        let approvedWriteInFlight = false;
        let excelMarkdown = null;
        let generation = 0;
        let timer = null;
        let delay = 1200;
        let backoff = 1000;
        let lastRenderSignature = '';
        let lastSubmittedPrompt = '';

        function loadSavedState() {
            try {
                const raw = window.sessionStorage.getItem(STORAGE_KEY);
                if (!raw) {
                    return { conversationId: null, isOpen: false, isExpanded: false, pageBoardId: 0, justRefreshed: false };
                }
                const parsed = JSON.parse(raw);
                return {
                    conversationId: typeof parsed?.conversationId === 'string' && parsed.conversationId.length > 0
                        ? parsed.conversationId
                        : null,
                    isOpen: parsed?.isOpen === true,
                    isExpanded: parsed?.isExpanded === true,
                    pageBoardId: Number.isInteger(parsed?.pageBoardId) ? parsed.pageBoardId : 0,
                    justRefreshed: parsed?.justRefreshed === true
                };
            } catch {
                return { conversationId: null, isOpen: false, isExpanded: false, pageBoardId: 0, justRefreshed: false };
            }
        }

        function saveState(extra = {}) {
            try {
                window.sessionStorage.setItem(STORAGE_KEY, JSON.stringify({
                    conversationId,
                    isOpen,
                    isExpanded,
                    pageBoardId,
                    justRefreshed: extra.justRefreshed === true
                }));
            } catch {
                // Ignore storage quota / privacy mode errors
            }
        }

        function autoResizeTextarea() {
            if (!input.value) {
                input.style.height = '';
                input.style.overflowY = 'hidden';
            } else {
                input.style.height = 'auto';
                const nextHeight = Math.min(input.scrollHeight, 108);
                input.style.height = `${nextHeight}px`;
                input.style.overflowY = input.scrollHeight > 108 ? 'auto' : 'hidden';
            }
            updateSendDisabled();
        }

        function updateSendDisabled() {
            sendBtn.disabled = busy || uploadingExcel || input.value.trim().length === 0;
            if (attachBtn) {
                attachBtn.disabled = busy || uploadingExcel;
            }
        }

        function setBusy(nextBusy) {
            busy = nextBusy;
            root.classList.toggle('is-busy', nextBusy);
            sendBtn.hidden = nextBusy;
            stopBtn.hidden = !nextBusy;
            stopBtn.disabled = !nextBusy;
            updateSendDisabled();
        }

        function createRetryIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute('d', 'M13.2 8A5.2 5.2 0 1 1 11.7 4.3M13.2 2.8V5.6H10.4');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.5');
            path.setAttribute('stroke-linecap', 'round');
            path.setAttribute('stroke-linejoin', 'round');
            svg.append(path);
            return svg;
        }

        function createCopyIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const rect = document.createElementNS(ns, 'rect');
            rect.setAttribute('x', '5.2');
            rect.setAttribute('y', '5.2');
            rect.setAttribute('width', '7.6');
            rect.setAttribute('height', '8.2');
            rect.setAttribute('rx', '1.5');
            rect.setAttribute('stroke', 'currentColor');
            rect.setAttribute('stroke-width', '1.4');
            const back = document.createElementNS(ns, 'path');
            back.setAttribute('d', 'M3.2 10.6V3.7C3.2 2.9 3.9 2.2 4.7 2.2H10.6');
            back.setAttribute('stroke', 'currentColor');
            back.setAttribute('stroke-width', '1.4');
            back.setAttribute('stroke-linecap', 'round');
            svg.append(rect, back);
            return svg;
        }

        function createDownArrowIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute('d', 'M8 3.2V12.2M4.3 8.8L8 12.5L11.7 8.8');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.6');
            path.setAttribute('stroke-linecap', 'round');
            path.setAttribute('stroke-linejoin', 'round');
            svg.append(path);
            return svg;
        }

        const scrollBottomBtn = document.createElement('button');
        scrollBottomBtn.type = 'button';
        scrollBottomBtn.className = 'kanban-scroll-bottom-btn';
        scrollBottomBtn.hidden = true;
        scrollBottomBtn.setAttribute('aria-label', 'Scroll to bottom');
        scrollBottomBtn.append(createDownArrowIconSvg());
        scrollBottomBtn.addEventListener('click', () => {
            viewport.scrollTo({ top: viewport.scrollHeight, behavior: 'smooth' });
            scrollBottomBtn.hidden = true;
        });
        viewport.insertAdjacentElement('afterend', scrollBottomBtn);

        function isNearBottom() {
            return viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight < 88;
        }

        function syncScrollBottomBtn() {
            const dist = viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight;
            scrollBottomBtn.hidden = dist <= 120;
        }

        viewport.addEventListener('scroll', syncScrollBottomBtn, { passive: true });

        function setStatusBanner(message, options = {}) {
            if (!statusEl) return;
            const isSuccess = options.isSuccess === true;
            const showRefresh = options.showRefresh === true;
            const showRetry = options.showRetry === true;
            statusEl.classList.toggle('is-success', isSuccess);
            statusEl.replaceChildren();
            if (!message) {
                statusEl.hidden = true;
                return;
            }
            const textSpan = document.createElement('span');
            textSpan.className = 'kanban-assistant-status-text';
            textSpan.textContent = message;
            statusEl.append(textSpan);
            if (showRefresh) {
                const refreshBtn = document.createElement('button');
                refreshBtn.type = 'button';
                refreshBtn.className = 'kanban-assistant-refresh-btn';
                refreshBtn.textContent = form.dataset.refreshNow || 'Refresh now';
                refreshBtn.addEventListener('click', () => {
                    saveState({ justRefreshed: true });
                    window.location.reload();
                });
                statusEl.append(refreshBtn);
            }
            if (showRetry && lastSubmittedPrompt && !busy) {
                const retryBtn = document.createElement('button');
                retryBtn.type = 'button';
                retryBtn.className = 'kanban-assistant-retry-btn';
                retryBtn.setAttribute('aria-label', 'Retry');
                retryBtn.title = 'Retry';
                retryBtn.append(createRetryIconSvg());
                retryBtn.addEventListener('click', () => {
                    const prompt = lastSubmittedPrompt;
                    if (!prompt || busy) return;
                    void sendMessageText(prompt);
                });
                statusEl.append(retryBtn);
            }
            statusEl.hidden = false;
        }

        function clearExcelFile() {
            excelMarkdown = null;
            if (fileChip) fileChip.hidden = true;
            if (fileNameEl) fileNameEl.textContent = '';
            if (excelInput) excelInput.value = '';
        }

        function showExcelFile(name) {
            if (fileNameEl) fileNameEl.textContent = name;
            if (fileChip) fileChip.hidden = false;
        }

        function scrollToBottom(force = false) {
            window.requestAnimationFrame(() => {
                if (force || isNearBottom()) {
                    viewport.scrollTop = viewport.scrollHeight;
                }
                syncScrollBottomBtn();
            });
        }

        function setOpen(nextOpen, skipAnimate = false) {
            if (skipAnimate) {
                root.classList.add('no-animate');
            }
            isOpen = nextOpen;
            root.classList.toggle('is-open', nextOpen);
            if (nextOpen) {
                root.classList.remove('has-unread');
            } else {
                setHistoryOpen(false);
            }
            panel.setAttribute('aria-hidden', (!nextOpen).toString());
            toggleBtn.setAttribute('aria-expanded', nextOpen.toString());
            saveState();
            if (skipAnimate) {
                window.requestAnimationFrame(() => root.classList.remove('no-animate'));
            }
            if (nextOpen) {
                window.setTimeout(() => {
                    input.focus();
                    scrollToBottom(true);
                }, 140);
            }
        }

        function setExpanded(nextExpanded) {
            isExpanded = nextExpanded;
            root.classList.toggle('is-expanded', nextExpanded);
            if (expandBtn) {
                expandBtn.classList.toggle('is-active', nextExpanded);
                expandBtn.setAttribute('aria-pressed', nextExpanded.toString());
            }
            saveState();
        }

        function setHistoryOpen(nextOpen) {
            historyOpen = nextOpen;
            if (historyPopover) historyPopover.hidden = !nextOpen;
            if (historyBtn) {
                historyBtn.classList.toggle('is-active', nextOpen);
                historyBtn.setAttribute('aria-expanded', nextOpen.toString());
            }
            if (nextOpen) {
                void refreshSessions();
            }
        }

        function updateHistoryBadge() {
            if (!historyBadge) return;
            const count = recentSessions.length;
            const shouldShow = count > 1 || (count === 1 && !conversationId);
            historyBadge.hidden = !shouldShow;
            if (shouldShow) {
                historyBadge.textContent = count > 9 ? '9+' : String(count);
            }
        }

        function renderHistoryList() {
            if (!historyListEl || !historyEmptyEl) return;
            historyListEl.replaceChildren();
            historyEmptyEl.hidden = recentSessions.length > 0;
            updateHistoryBadge();

            for (const session of recentSessions.slice(0, 12)) {
                const row = document.createElement('div');
                row.className = 'kanban-assistant-history-item';
                if (session.Id === conversationId) {
                    row.classList.add('is-current');
                }

                const selectBtn = document.createElement('button');
                selectBtn.type = 'button';
                selectBtn.className = 'kanban-assistant-history-select';

                const titleEl = document.createElement('span');
                titleEl.className = 'kanban-assistant-history-title';
                titleEl.textContent = session.Title || form.dataset.historyUntitled || 'Conversation';

                const metaEl = document.createElement('span');
                metaEl.className = 'kanban-assistant-history-meta';

                if (session.Id === conversationId) {
                    const pill = document.createElement('span');
                    pill.className = 'kanban-assistant-history-pill';
                    pill.textContent = form.dataset.historyCurrent || 'Current';
                    metaEl.append(pill);
                } else if (session.State === 'Thinking') {
                    const pill = document.createElement('span');
                    pill.className = 'kanban-assistant-history-pill';
                    pill.textContent = form.dataset.historyThinking || 'Generating…';
                    metaEl.append(pill);
                } else if (session.State === 'AwaitingApproval') {
                    const pill = document.createElement('span');
                    pill.className = 'kanban-assistant-history-pill';
                    pill.textContent = form.dataset.historyApproval || 'Pending approval';
                    metaEl.append(pill);
                } else if (session.State === 'Error') {
                    const pill = document.createElement('span');
                    pill.className = 'kanban-assistant-history-pill';
                    pill.textContent = form.dataset.historyError || 'Error';
                    metaEl.append(pill);
                }

                const rel = formatRelativeTime(session.LastActivity);
                if (rel) {
                    const timeSpan = document.createElement('span');
                    timeSpan.textContent = rel;
                    metaEl.append(timeSpan);
                }

                selectBtn.append(titleEl, metaEl);
                selectBtn.addEventListener('click', () => {
                    void switchConversation(session.Id);
                });

                row.append(selectBtn);
                historyListEl.append(row);
            }
        }

        async function refreshSessions() {
            try {
                const res = await window.fetch(form.dataset.sessions, { cache: 'no-store' });
                if (!res.ok || res.redirected) return;
                const data = await res.json();
                if (Array.isArray(data)) {
                    recentSessions = data;
                    renderHistoryList();
                }
            } catch {
                // Ignore transient errors
            }
        }

        async function switchConversation(targetId) {
            setHistoryOpen(false);
            if (!targetId) return;
            window.clearTimeout(timer);
            generation++;
            conversationId = targetId;
            approvedWriteInFlight = false;
            lastRenderSignature = '';
            messagesEl.replaceChildren();
            liveEl.hidden = true;
            setStatusBanner('');
            saveState();
            const currentGeneration = generation;
            await poll(currentGeneration);
        }

        function resetConversationState() {
            if (conversationId && busy) {
                void window.fetch(`${form.dataset.cancel}?conversationId=${encodeURIComponent(conversationId)}`, {
                    method: 'POST',
                    headers: csrfOnlyHeaders
                }).catch(() => {});
            }
            closeStream();
            clearStreamingBubble();
            window.clearTimeout(timer);
            generation++;
            conversationId = null;
            approvedWriteInFlight = false;
            decidingAdvice = false;
            lastRenderSignature = '';
            lastSubmittedPrompt = '';
            clearExcelFile();
            setBusy(false);
            setStatusBanner('');
            messagesEl.replaceChildren();
            liveEl.hidden = true;
            liveEl.replaceChildren();
            if (welcome) welcome.hidden = false;
            saveState();
            renderHistoryList();
        }

        function setAllAdviceButtonsDisabled(disabled) {
            for (const btn of messagesEl.querySelectorAll('.kanban-advice-btn')) {
                btn.disabled = disabled;
            }
        }

        function createCheckIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute('d', 'M3.5 8.4L6.6 11.4L12.5 4.8');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.8');
            path.setAttribute('stroke-linecap', 'round');
            path.setAttribute('stroke-linejoin', 'round');
            svg.append(path);
            return svg;
        }

        function renderKanbanTimelineList(toolNames, activeTrailingText = null) {
            const list = document.createElement('ol');
            list.className = 'kanban-timeline';
            for (const name of toolNames || []) {
                const li = document.createElement('li');
                li.className = 'kanban-timeline-step is-done';
                const dot = document.createElement('span');
                dot.className = 'kanban-timeline-dot';
                dot.append(createCheckIconSvg());
                const label = document.createElement('span');
                label.className = 'kanban-timeline-text';
                label.textContent = String(name).replace(/_/g, ' ');
                li.append(dot, label);
                list.append(li);
            }
            if (activeTrailingText) {
                const li = document.createElement('li');
                li.className = 'kanban-timeline-step is-active';
                const dot = document.createElement('span');
                dot.className = 'kanban-timeline-dot';
                const spinner = document.createElement('span');
                spinner.className = 'kanban-timeline-spinner';
                dot.append(spinner);
                const label = document.createElement('span');
                label.className = 'kanban-timeline-text';
                label.textContent = activeTrailingText;
                li.append(dot, label);
                list.append(li);
            }
            return list;
        }

        function createToolTrailElement(toolNames) {
            if (!toolNames || toolNames.length === 0) return null;
            const details = document.createElement('details');
            details.className = 'kanban-trail-details';

            const summary = document.createElement('summary');
            summary.className = 'kanban-trail-summary';
            const summaryLabel = document.createElement('span');
            summaryLabel.textContent = `${form.dataset.trailTools || 'Tool activity'} (${toolNames.length})`;
            const ns = 'http://www.w3.org/2000/svg';
            const chevron = document.createElementNS(ns, 'svg');
            chevron.setAttribute('viewBox', '0 0 16 16');
            chevron.setAttribute('fill', 'none');
            chevron.setAttribute('class', 'kanban-trail-chevron');
            const chevPath = document.createElementNS(ns, 'path');
            chevPath.setAttribute('d', 'M4.5 6.2L8 9.7L11.5 6.2');
            chevPath.setAttribute('stroke', 'currentColor');
            chevPath.setAttribute('stroke-width', '1.5');
            chevPath.setAttribute('stroke-linecap', 'round');
            chevPath.setAttribute('stroke-linejoin', 'round');
            chevron.append(chevPath);
            summary.append(summaryLabel, chevron);
            details.append(summary);

            const body = document.createElement('div');
            body.className = 'kanban-trail-list';
            body.append(renderKanbanTimelineList(toolNames));
            details.append(body);
            return details;
        }

        function createAdviceCard(advice) {
            const card = document.createElement('div');
            card.className = 'kanban-advice-card';
            card.dataset.adviceId = advice.AdviceId;

            const header = document.createElement('div');
            header.className = 'kanban-advice-header';

            const title = document.createElement('div');
            title.className = 'kanban-advice-title';
            title.textContent = advice.ToolDisplayName || 'Action';

            const statusPill = document.createElement('span');
            statusPill.className = 'kanban-advice-status-pill';
            statusPill.textContent = form.dataset.advicePending || 'Pending approval';

            header.append(title, statusPill);
            card.append(header);

            if (Array.isArray(advice.Parameters) && advice.Parameters.length > 0) {
                const paramsDiv = document.createElement('div');
                paramsDiv.className = 'kanban-advice-params';
                for (const p of advice.Parameters) {
                    const row = document.createElement('div');
                    row.className = 'kanban-advice-param-row';
                    const keySpan = document.createElement('span');
                    keySpan.className = 'kanban-advice-param-key';
                    keySpan.textContent = p.DisplayKey || p.Key || '';
                    const valSpan = document.createElement('span');
                    valSpan.className = 'kanban-advice-param-value';
                    valSpan.textContent = p.Value != null ? String(p.Value) : '';
                    row.append(keySpan, valSpan);
                    paramsDiv.append(row);
                }
                card.append(paramsDiv);
            } else if (advice.ParameterDisplay) {
                const detail = document.createElement('div');
                detail.className = 'kanban-advice-detail';
                detail.textContent = advice.ParameterDisplay;
                card.append(detail);
            }

            if (advice.ResolvedName) {
                const resolved = document.createElement('div');
                resolved.className = 'kanban-advice-resolved';
                resolved.textContent = advice.ResolvedName;
                card.append(resolved);
            }

            const actions = document.createElement('div');
            actions.className = 'kanban-advice-actions';

            const approveBtn = document.createElement('button');
            approveBtn.type = 'button';
            approveBtn.className = 'kanban-advice-btn kanban-advice-btn-approve';
            approveBtn.textContent = form.dataset.adviceApprove || 'Approve';
            approveBtn.disabled = decidingAdvice;

            const rejectBtn = document.createElement('button');
            rejectBtn.type = 'button';
            rejectBtn.className = 'kanban-advice-btn kanban-advice-btn-reject';
            rejectBtn.textContent = form.dataset.adviceReject || 'Reject';
            rejectBtn.disabled = decidingAdvice;

            approveBtn.addEventListener('click', () => {
                void decideAdvice(advice.AdviceId, true);
            });

            rejectBtn.addEventListener('click', () => {
                void decideAdvice(advice.AdviceId, false);
            });

            actions.append(approveBtn, rejectBtn);
            card.append(actions);
            return card;
        }

        async function decideAdvice(adviceId, approve) {
            if (!conversationId || decidingAdvice) return;
            decidingAdvice = true;
            setAllAdviceButtonsDisabled(true);
            setStatusBanner(approve ? form.dataset.approving : form.dataset.rejecting);
            const currentGeneration = ++generation;
            try {
                const endpoint = approve ? form.dataset.approve : form.dataset.reject;
                const url = `${endpoint}?conversationId=${encodeURIComponent(conversationId)}&adviceId=${encodeURIComponent(adviceId)}`;
                const response = await window.fetch(url, {
                    method: 'POST',
                    headers: csrfOnlyHeaders
                });
                if (currentGeneration !== generation) return;
                if (!response.ok || response.redirected) {
                    throw new Error('decision failed');
                }
                if (approve) {
                    approvedWriteInFlight = true;
                }
                decidingAdvice = false;
                setBusy(true);
                delay = 600;
                backoff = 1000;
                await poll(currentGeneration);
            } catch {
                if (currentGeneration === generation) {
                    decidingAdvice = false;
                    setAllAdviceButtonsDisabled(false);
                    setStatusBanner(form.dataset.error);
                }
            }
        }

        async function approveAllAdvice() {
            if (!conversationId || decidingAdvice) return;
            decidingAdvice = true;
            setAllAdviceButtonsDisabled(true);
            setStatusBanner(form.dataset.approvingAll || form.dataset.approving);
            const currentGeneration = ++generation;
            try {
                const url = `${form.dataset.approveAll}?conversationId=${encodeURIComponent(conversationId)}`;
                const response = await window.fetch(url, {
                    method: 'POST',
                    headers: csrfOnlyHeaders
                });
                if (currentGeneration !== generation) return;
                if (!response.ok || response.redirected) {
                    throw new Error('approveAll failed');
                }
                approvedWriteInFlight = true;
                decidingAdvice = false;
                setBusy(true);
                delay = 600;
                backoff = 1000;
                await poll(currentGeneration);
            } catch {
                if (currentGeneration === generation) {
                    decidingAdvice = false;
                    setAllAdviceButtonsDisabled(false);
                    setStatusBanner(form.dataset.error);
                }
            }
        }

        function renderLiveStage(state, activeToolNames = []) {
            if (state !== 'Thinking') {
                liveEl.hidden = true;
                liveEl.replaceChildren();
                return;
            }

            liveEl.hidden = false;
            liveEl.replaceChildren();

            const header = document.createElement('div');
            header.className = 'kanban-live-header';

            const iconWrap = document.createElement('div');
            iconWrap.className = 'kanban-live-pulse-icon';
            iconWrap.innerHTML = '<svg viewBox="0 0 20 20" fill="none" aria-hidden="true"><circle cx="9" cy="9" r="5.5" stroke="currentColor" stroke-width="1.8"/><path d="M13.2 13.2L16.8 16.8" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"/></svg>';

            const headline = document.createElement('span');
            headline.className = 'kanban-live-headline';
            headline.textContent = pageBoardId > 0
                ? (form.dataset.thinkingBoard || 'Thinking…')
                : (form.dataset.thinkingGeneral || 'Thinking…');

            header.append(iconWrap, headline);
            liveEl.append(header);

            const progress = document.createElement('div');
            progress.className = 'kanban-live-progress';
            liveEl.append(progress);

            if (Array.isArray(activeToolNames) && activeToolNames.length > 0) {
                const stream = document.createElement('div');
                stream.className = 'kanban-live-stream';
                stream.append(renderKanbanTimelineList(activeToolNames, headline.textContent));
                liveEl.append(stream);
            }
        }

        function renderConversation(stateData) {
            const messages = Array.isArray(stateData.Messages) ? stateData.Messages : [];
            const pendingAdvice = Array.isArray(stateData.PendingAdvice) ? stateData.PendingAdvice : [];
            const toolCallCount = messages.reduce((sum, m) => sum + (Array.isArray(m?.ToolCalls) ? m.ToolCalls.length : 0), 0);
            const signature = JSON.stringify({
                state: stateData.State,
                msgCount: messages.length,
                toolCallCount,
                lastContent: messages.length > 0 ? messages[messages.length - 1].Content : '',
                adviceIds: pendingAdvice.map(a => `${a.AdviceId}:${a.Status}`)
            });

            if (signature === lastRenderSignature) {
                return;
            }
            lastRenderSignature = signature;

            const hadStreamingEl = Boolean(streamingEl && streamingEl.parentNode === messagesEl);
            if (hadStreamingEl) {
                streamingEl.remove();
            }

            const hasContent = messages.length > 0 || pendingAdvice.length > 0 || stateData.State === 'Thinking' || Boolean(streamingText);
            if (welcome) welcome.hidden = hasContent;

            messagesEl.replaceChildren();

            let pendingToolTrail = [];
            for (const msg of messages) {
                if (!msg) continue;
                if (msg.Role === 'tool') continue;

                if (msg.Role === 'assistant' && Array.isArray(msg.ToolCalls) && msg.ToolCalls.length > 0) {
                    for (const tc of msg.ToolCalls) {
                        if (tc?.Name) pendingToolTrail.push(tc.Name);
                    }
                    if (!msg.Content || !msg.Content.trim()) {
                        continue;
                    }
                }

                const row = document.createElement('div');
                row.className = `kanban-msg ${msg.Role === 'user' ? 'kanban-msg-user' : 'kanban-msg-assistant'}`;

                const bubble = document.createElement('div');
                bubble.className = 'kanban-msg-bubble';

                if (msg.Role === 'assistant') {
                    const trail = createToolTrailElement(pendingToolTrail);
                    if (trail) bubble.append(trail);
                    pendingToolTrail = [];

                    const md = document.createElement('div');
                    md.className = 'kanban-assistant-markdown';
                    renderMarkdownSafe(md, msg.Content || '');
                    bubble.append(md);

                    if (msg.Content && msg.Content.trim().length > 0) {
                        const actionsRow = document.createElement('div');
                        actionsRow.className = 'kanban-msg-actions';
                        const copyBtn = document.createElement('button');
                        copyBtn.type = 'button';
                        copyBtn.className = 'kanban-msg-copy-btn';
                        copyBtn.setAttribute('aria-label', 'Copy');
                        copyBtn.title = 'Copy';
                        copyBtn.append(createCopyIconSvg());
                        copyBtn.addEventListener('click', async () => {
                            try {
                                await navigator.clipboard.writeText(msg.Content || '');
                                copyBtn.classList.add('is-copied');
                                copyBtn.replaceChildren(createCheckIconSvg());
                                window.setTimeout(() => {
                                    copyBtn.classList.remove('is-copied');
                                    copyBtn.replaceChildren(createCopyIconSvg());
                                }, 1800);
                            } catch {
                                // Clipboard permission denied.
                            }
                        });
                        actionsRow.append(copyBtn);
                        bubble.append(actionsRow);
                    }
                } else {
                    pendingToolTrail = [];
                    lastSubmittedPrompt = (msg.Content || '').trim() || lastSubmittedPrompt;
                    bubble.textContent = msg.Content || '';
                }

                row.append(bubble);
                messagesEl.append(row);
            }

            if (pendingAdvice.length >= 2) {
                const bulkBar = document.createElement('div');
                bulkBar.className = 'kanban-advice-bulk-bar';

                const label = document.createElement('span');
                label.textContent = `${pendingAdvice.length} ${form.dataset.advicePendingCount || 'pending actions'}`;

                const approveAllBtn = document.createElement('button');
                approveAllBtn.type = 'button';
                approveAllBtn.className = 'kanban-advice-btn kanban-advice-btn-approve';
                approveAllBtn.textContent = form.dataset.adviceApproveAll || 'Approve All';
                approveAllBtn.disabled = decidingAdvice;
                approveAllBtn.addEventListener('click', () => {
                    void approveAllAdvice();
                });

                bulkBar.append(label, approveAllBtn);
                messagesEl.append(bulkBar);
            }

            for (const advice of pendingAdvice) {
                messagesEl.append(createAdviceCard(advice));
            }

            if (hadStreamingEl && streamingEl && streamingText && stateData.State === 'Thinking') {
                messagesEl.append(streamingEl);
            }

            const effectiveState = (stateData.State === 'AwaitingApproval' && pendingAdvice.length === 0)
                ? 'Thinking'
                : stateData.State;
            renderLiveStage(effectiveState, pendingToolTrail);
            scrollToBottom();
        }

        let activeEventSource = null;
        let streamingEl = null;
        let streamingMdEl = null;
        let streamingText = '';
        let streamingRenderScheduled = false;

        function closeStream() {
            if (activeEventSource) {
                activeEventSource.close();
                activeEventSource = null;
            }
        }

        function clearStreamingBubble() {
            streamingText = '';
            streamingRenderScheduled = false;
            if (streamingEl) {
                streamingEl.remove();
                streamingEl = null;
                streamingMdEl = null;
            }
        }

        function ensureStreamingBubble() {
            if (streamingEl && streamingEl.isConnected) return streamingMdEl;
            const row = document.createElement('div');
            row.className = 'kanban-msg kanban-msg-assistant kanban-msg-streaming';
            row.dataset.streaming = 'true';
            const bubble = document.createElement('div');
            bubble.className = 'kanban-msg-bubble';
            const md = document.createElement('div');
            md.className = 'kanban-assistant-markdown';
            bubble.append(md);
            row.append(bubble);
            messagesEl.append(row);
            if (welcome) welcome.hidden = true;
            streamingEl = row;
            streamingMdEl = md;
            return md;
        }

        function flushStreamingRender() {
            streamingRenderScheduled = false;
            if (!streamingText) {
                clearStreamingBubble();
                return;
            }
            const md = ensureStreamingBubble();
            renderMarkdownSafe(md, streamingText);
            scrollToBottom();
        }

        function applyStreamingDelta(delta, reset) {
            if (reset) {
                if (!delta) {
                    clearStreamingBubble();
                    return;
                }
                streamingText = '';
            }
            if (!delta) return;
            streamingText += delta;
            if (!streamingRenderScheduled) {
                streamingRenderScheduled = true;
                window.requestAnimationFrame(flushStreamingRender);
            }
        }

        function applyStateData(stateData, currentGeneration) {
            if (currentGeneration !== generation) return false;
            renderConversation(stateData);

            const pendingAdvice = Array.isArray(stateData.PendingAdvice) ? stateData.PendingAdvice : [];
            const isTransitioningApproval = stateData.State === 'AwaitingApproval' && pendingAdvice.length === 0;
            if (stateData.State === 'Thinking' || isTransitioningApproval) {
                setBusy(true);
                if (typeof stateData.StreamingText === 'string' && stateData.StreamingText.length > streamingText.length) {
                    streamingText = stateData.StreamingText;
                    flushStreamingRender();
                } else if (streamingEl && streamingText && !streamingEl.isConnected) {
                    messagesEl.append(streamingEl);
                }
                return true;
            }

            clearStreamingBubble();
            closeStream();
            setBusy(false);
            if (!isOpen) {
                root.classList.add('has-unread');
            }

            if (stateData.State === 'AwaitingApproval') {
                setStatusBanner(form.dataset.awaitingApproval);
            } else if (stateData.State === 'Error') {
                approvedWriteInFlight = false;
                setStatusBanner(stateData.ErrorMessage || form.dataset.error, { showRetry: true });
            } else if (stateData.State === 'Completed') {
                if (approvedWriteInFlight) {
                    if (handleApprovedWriteCompleted()) {
                        return false;
                    }
                } else if (!statusEl.classList.contains('is-success')) {
                    setStatusBanner('');
                }
            }

            void refreshSessions();
            return false;
        }

        function openStream(currentGeneration) {
            if (currentGeneration !== generation || !conversationId) return false;
            if (typeof window.EventSource !== 'function' || !form.dataset.stream) return false;
            closeStream();
            window.clearTimeout(timer);

            const es = new window.EventSource(`${form.dataset.stream}?conversationId=${encodeURIComponent(conversationId)}`);
            activeEventSource = es;

            es.addEventListener('delta', event => {
                if (currentGeneration !== generation || activeEventSource !== es) return;
                try {
                    const payload = JSON.parse(event.data);
                    applyStreamingDelta(payload.Text || '', payload.Reset === true);
                } catch {
                    // Ignore malformed delta frames.
                }
            });

            es.addEventListener('snapshot', event => {
                if (currentGeneration !== generation || activeEventSource !== es) return;
                try {
                    const stateData = JSON.parse(event.data);
                    const stillRunning = applyStateData(stateData, currentGeneration);
                    if (!stillRunning) {
                        closeStream();
                    }
                } catch {
                    // Ignore malformed snapshot frames.
                }
            });

            es.onerror = () => {
                if (currentGeneration !== generation || activeEventSource !== es) return;
                closeStream();
                if (busy) {
                    delay = 900;
                    schedule(currentGeneration);
                }
            };
            return true;
        }

        function handleApprovedWriteCompleted() {
            approvedWriteInFlight = false;
            const autoReloadPage = pageKind === 'board' || pageKind === 'gantt' || pageKind === 'card';
            if (autoReloadPage && !hasUnsavedPageEdits(pageKind)) {
                saveState({ justRefreshed: true });
                window.location.reload();
                return true;
            }
            setStatusBanner(form.dataset.boardUpdated || 'Board updated.', {
                isSuccess: true,
                showRefresh: true
            });
            return false;
        }

        function schedule(currentGeneration) {
            window.clearTimeout(timer);
            timer = window.setTimeout(() => void poll(currentGeneration), delay);
        }

        async function poll(currentGeneration) {
            if (currentGeneration !== generation || !conversationId) return;
            try {
                const response = await window.fetch(
                    `${form.dataset.status}?conversationId=${encodeURIComponent(conversationId)}`,
                    { cache: 'no-store' }
                );
                if (currentGeneration !== generation) return;
                if ([401, 403, 404].includes(response.status) || response.redirected) {
                    setStatusBanner(form.dataset.lost);
                    setBusy(false);
                    conversationId = null;
                    approvedWriteInFlight = false;
                    saveState();
                    return;
                }
                if (response.status === 429) {
                    backoff = Math.min(backoff * 2, 30000);
                    delay = Math.round(backoff * (0.5 + Math.random() * 0.5));
                    setStatusBanner(form.dataset.rateLimited);
                    schedule(currentGeneration);
                    return;
                }
                if (!response.ok) throw new Error('status');

                backoff = 1000;
                const stateData = await response.json();
                const stillRunning = applyStateData(stateData, currentGeneration);
                if (stillRunning) {
                    if (!activeEventSource && !openStream(currentGeneration)) {
                        const pendingAdvice = Array.isArray(stateData.PendingAdvice) ? stateData.PendingAdvice : [];
                        const isTransitioningApproval = stateData.State === 'AwaitingApproval' && pendingAdvice.length === 0;
                        delay = isTransitioningApproval ? 800 : 1500;
                        schedule(currentGeneration);
                    }
                }
            } catch {
                if (currentGeneration === generation) {
                    setStatusBanner(form.dataset.retrying);
                    delay = Math.min(Math.max(delay * 2, 2000), 15000);
                    schedule(currentGeneration);
                }
            }
        }

        async function handleExcelFileChange() {
            if (!excelInput || !excelInput.files || excelInput.files.length === 0) return;
            const file = excelInput.files[0];
            const ext = (file.name.split('.').pop() || '').toLowerCase();
            if (ext !== 'xlsx') {
                setStatusBanner(form.dataset.excelOnlyXlsx);
                clearExcelFile();
                return;
            }
            if (file.size > MAX_EXCEL_BYTES) {
                setStatusBanner(form.dataset.excelTooLarge);
                clearExcelFile();
                return;
            }

            uploadingExcel = true;
            updateSendDisabled();
            setStatusBanner(form.dataset.excelUploading);

            const formData = new FormData();
            formData.append('file', file);
            try {
                const response = await window.fetch(form.dataset.convertExcel, {
                    method: 'POST',
                    headers: csrfOnlyHeaders,
                    body: formData
                });
                if (!response.ok || response.redirected) {
                    let errMsg = form.dataset.excelFailed;
                    try {
                        const errData = await response.json();
                        if (errData?.Error) errMsg = errData.Error;
                    } catch {
                        // ignore
                    }
                    throw new Error(errMsg);
                }
                const data = await response.json();
                excelMarkdown = data.markdown || null;
                showExcelFile(data.fileName || file.name);
                setStatusBanner(form.dataset.excelAttached, { isSuccess: true });
            } catch (err) {
                clearExcelFile();
                setStatusBanner(err?.message || form.dataset.excelFailed);
            } finally {
                uploadingExcel = false;
                if (excelInput) excelInput.value = '';
                updateSendDisabled();
            }
        }

        async function sendMessageText(rawText) {
            const message = (rawText || '').trim();
            if (!message || busy || uploadingExcel) return;
            lastSubmittedPrompt = message;

            const currentGeneration = ++generation;
            setHistoryOpen(false);
            setStatusBanner('');
            setBusy(true);

            if (welcome) welcome.hidden = true;
            const optimisticUser = document.createElement('div');
            optimisticUser.className = 'kanban-msg kanban-msg-user';
            const optimisticBubble = document.createElement('div');
            optimisticBubble.className = 'kanban-msg-bubble';
            optimisticBubble.textContent = message;
            optimisticUser.append(optimisticBubble);
            messagesEl.append(optimisticUser);
            renderLiveStage('Thinking');
            scrollToBottom(true);

            const payload = {
                BoardId: pageBoardId,
                Message: message
            };
            if (conversationId) {
                payload.ConversationId = conversationId;
            }
            const pendingExcel = excelMarkdown;
            if (pendingExcel) {
                payload.ExcelMarkdown = pendingExcel;
            }

            try {
                const response = await window.fetch(form.dataset.send, {
                    method: 'POST',
                    headers: jsonHeaders,
                    body: JSON.stringify(payload)
                });
                if (currentGeneration !== generation) return;
                if (response.redirected) throw new Error('auth');

                const result = await response.json();
                if (!response.ok) {
                    optimisticUser.remove();
                    liveEl.hidden = true;
                    setStatusBanner(result.Error || result.ErrorMessage || form.dataset.error, { showRetry: true });
                    setBusy(false);
                    return;
                }

                conversationId = result.ConversationId;
                lastRenderSignature = '';
                clearExcelFile();
                input.value = '';
                autoResizeTextarea();
                saveState();
                clearStreamingBubble();
                if (!openStream(currentGeneration)) {
                    delay = 700;
                    backoff = 1000;
                    await poll(currentGeneration);
                }
            } catch {
                if (currentGeneration === generation) {
                    optimisticUser.remove();
                    liveEl.hidden = true;
                    setStatusBanner(form.dataset.error, { showRetry: true });
                    setBusy(false);
                }
            }
        }

        // Event bindings
        toggleBtn.addEventListener('click', () => setOpen(!isOpen));
        minimizeBtn?.addEventListener('click', () => setOpen(false));
        backdrop?.addEventListener('click', () => setOpen(false));
        expandBtn?.addEventListener('click', () => setExpanded(!isExpanded));

        historyBtn?.addEventListener('click', (e) => {
            e.stopPropagation();
            setHistoryOpen(!historyOpen);
        });

        document.addEventListener('click', (e) => {
            if (historyOpen && historyPopover && !historyPopover.contains(e.target) && !historyBtn?.contains(e.target)) {
                setHistoryOpen(false);
            }
        });

        document.addEventListener('keydown', (e) => {
            if (e.key === 'Escape') {
                if (historyOpen) {
                    setHistoryOpen(false);
                } else if (isOpen) {
                    setOpen(false);
                }
            }
        });

        resetBtn?.addEventListener('click', () => {
            resetConversationState();
            input.focus();
        });

        stopBtn.addEventListener('click', async () => {
            if (!conversationId || !busy) return;
            stopBtn.disabled = true;
            setStatusBanner(form.dataset.cancelling);
            try {
                await window.fetch(`${form.dataset.cancel}?conversationId=${encodeURIComponent(conversationId)}`, {
                    method: 'POST',
                    headers: csrfOnlyHeaders
                });
                window.clearTimeout(timer);
                generation++;
                approvedWriteInFlight = false;
                setBusy(false);
                liveEl.hidden = true;
                setStatusBanner(form.dataset.cancelled);
                void refreshSessions();
            } catch {
                stopBtn.disabled = false;
                setStatusBanner(form.dataset.error);
            }
        });

        attachBtn?.addEventListener('click', () => {
            if (!busy && !uploadingExcel) {
                excelInput?.click();
            }
        });
        excelInput?.addEventListener('change', () => {
            void handleExcelFileChange();
        });
        fileRemoveBtn?.addEventListener('click', () => {
            clearExcelFile();
            setStatusBanner('');
        });

        input.addEventListener('input', autoResizeTextarea);
        input.addEventListener('keydown', (e) => {
            if (e.key === 'Enter' && !e.shiftKey) {
                e.preventDefault();
                form.requestSubmit();
            }
        });

        form.addEventListener('submit', (e) => {
            e.preventDefault();
            void sendMessageText(input.value);
        });

        root.querySelectorAll('.kanban-assistant-starter-chip').forEach(btn => {
            btn.addEventListener('click', () => {
                const prompt = btn.dataset.starterPrompt || btn.textContent || '';
                if (!prompt.trim()) return;
                void sendMessageText(prompt);
            });
        });

        window.KanbanAssistant = {
            open: () => setOpen(true),
            close: () => setOpen(false),
            toggle: () => setOpen(!isOpen)
        };

        // Restore UI preferences & matching conversation if on same board/workspace
        const saved = loadSavedState();
        if (saved.isExpanded) {
            setExpanded(true);
        }
        if (saved.isOpen) {
            setOpen(true, true);
        }
        if (saved.justRefreshed) {
            setStatusBanner(form.dataset.boardRefreshed, { isSuccess: true });
            saveState({ justRefreshed: false });
        }
        if (saved.conversationId && saved.pageBoardId === pageBoardId) {
            conversationId = saved.conversationId;
            const currentGeneration = ++generation;
            void poll(currentGeneration);
        }
        void refreshSessions();
        autoResizeTextarea();
    }

    const root = document.getElementById('kanban-assistant-widget');
    if (root) {
        initFloatingWidget(root);
    }
})();
