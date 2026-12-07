"use strict";

import { createBatchSelection, matchesKeyword } from "./cabinet-batch.js?v=1";

const api = "/api/encrypted-cabinet";
const byId = id => document.getElementById(id);
const fields = byId("vault-fields"), send = byId("vault-send"), codeOut = byId("vault-code");
const text = byId("vault-text"), picker = byId("vault-files"), selected = byId("vault-selected");
const status = byId("vault-send-status"), progress = byId("vault-progress");
const pickup = byId("vault-pickup-code"), pickupError = byId("vault-pickup-error"), received = byId("vault-received");
const clock = new Intl.DateTimeFormat("zh-CN", { dateStyle: "short", timeStyle: "short" });
let draft, settings, sessionRequest, lookup, pickupTimer;
let files = [], items = [], sending = false;
let receivedItemId;
const historySearch = byId("vault-history-search");
const batch = createBatchSelection(byId("vault-received-tools"), received, indexes => {
    const query = new URLSearchParams();
    indexes.forEach(index => query.append("index", index));
    return api + "/items/" + encodeURIComponent(receivedItemId) + "/batch?" + query;
}, (query, count) => { byId("vault-no-matches").hidden = !query || count > 0; });

async function request(path, options = {}) {
    const response = await fetch(api + path, { cache: "no-store", ...options,
        headers: { "X-WFQ-Cabinet": "1", ...options.headers } });
    if (response.status === 204) return null;
    const data = await response.json().catch(() => ({}));
    if (!response.ok) {
        const error = new Error(data.message || (response.status === 413 ? "请求超过服务器允许的大小。" : "加密柜请求失败。"));
        error.status = response.status;
        throw error;
    }
    return data;
}

const post = (path, data, signal) => request(path, {
    method: "POST", signal,
    ...(data === undefined ? {} : { headers: { "Content-Type": "application/json" }, body: JSON.stringify(data) })
});

function size(bytes) {
    const units = ["B", "KB", "MB", "GB", "TB", "PB"];
    let i = 0;
    while (bytes >= 1024 && i < units.length - 1) { bytes /= 1024; i++; }
    return bytes.toFixed(i ? 1 : 0) + " " + units[i];
}

function row(label, detail, action) {
    const item = document.createElement("li");
    const info = document.createElement("div"), name = document.createElement("strong"), meta = document.createElement("small");
    name.textContent = label;
    meta.textContent = detail;
    info.append(name, meta);
    item.append(info);
    if (action) item.append(action);
    return item;
}

function renderHistory() {
    items = items.filter(item => Date.parse(item.expiresAt) > Date.now());
    historySearch.hidden = !items.length && !historySearch.value;
    const visible = items.filter(item => matchesKeyword(
        item.files.map(file => file.name).concat(item.hasText ? ["文字"] : []).join("、"), historySearch.value));
    const empty = byId("vault-no-history");
    empty.hidden = visible.length !== 0;
    empty.textContent = historySearch.value.trim() ? "没有匹配的发送记录" : "暂无发送记录";
    byId("vault-history").replaceChildren(...visible.map(item => {
        const title = item.files.map(file => file.name).concat(item.hasText ? ["文字"] : []).join("、");
        const remove = document.createElement("button");
        remove.type = "button";
        remove.className = "vault-action";
        remove.textContent = "撤回";
        remove.onclick = async () => {
            if (!confirm("撤回这次发送？撤回后，原口令不能再取件。")) return;
            remove.disabled = true;
            try {
                await request("/items/" + encodeURIComponent(item.id), { method: "DELETE" });
                items = items.filter(x => x.id !== item.id);
                if (!draft && codeOut.textContent === item.code) codeOut.textContent = "···";
                renderHistory();
                if (pickup.value === item.code) { clearPickup(); pickup.value = ""; }
            } catch (error) { status.textContent = error.message; remove.disabled = false; }
        };
        const detail = clock.format(new Date(item.expiresAt)) + " 到期";
        return row(title, codeOut.textContent === item.code ? detail : "口令 " + item.code + " · " + detail, remove);
    }));
}
historySearch.oninput = renderHistory;

function session() {
    if (sessionRequest) return sessionRequest;
    sessionRequest = post("/session").then(state => {
        settings = state;
        draft = state.draft;
        items = state.items;
        byId("vault-retention").textContent = "保留 " + state.retentionMinutes + " 分钟";
        codeOut.textContent = draft?.code ?? "···";
        fields.disabled = sending;
        pickup.disabled = false;
        status.textContent = !draft ? "暂时没有可用的口令，请稍后刷新。" :
            draft.uploading ? "已有未完成的上传，请在原页面完成或等待草稿过期。" : "";
        renderHistory();
        updateSend();
    }).finally(() => { sessionRequest = null; });
    return sessionRequest;
}

function updateSend() {
    send.disabled = sending || !draft || draft.uploading || (!files.length && !text.value.trim());
}

function prepareSend() {
    if (!sending && (!draft || Date.parse(draft.validUntil) <= Date.now())) {
        session().catch(error => { status.textContent = error.message; });
    }
    updateSend();
}

function pickFiles(list) {
    files = Array.from(list);
    selected.replaceChildren(...files.map(file => row(file.name, size(file.size))));
    selected.hidden = !files.length;
    prepareSend();
}

picker.onchange = () => pickFiles(picker.files);
text.oninput = prepareSend;
const drop = byId("vault-drop");
drop.ondragover = event => { event.preventDefault(); if (!fields.disabled) drop.classList.add("is-over"); };
drop.ondragleave = () => drop.classList.remove("is-over");
drop.ondrop = event => {
    event.preventDefault();
    drop.classList.remove("is-over");
    if (!fields.disabled) pickFiles(event.dataTransfer.files);
};

byId("vault-send-form").onsubmit = async event => {
    event.preventDefault();
    if (sending || !settings) return;
    const message = text.value;
    if (files.length > settings.maxFiles) { status.textContent = "每次最多发送 " + settings.maxFiles + " 个文件。"; return; }
    if (new TextEncoder().encode(message).length > settings.maxTextBytes) {
        status.textContent = "文字超过 1 MiB，请作为文件发送。";
        return;
    }
    if (!files.length && !message.trim()) return;
    sending = fields.disabled = true;
    updateSend();
    const pending = files.slice();
    let base, started = false;
    try {
        if (!draft || Date.parse(draft.validUntil) <= Date.now()) await session();
        if (!draft || draft.uploading) throw new Error("当前没有可用的发送口令。");
        base = "/drafts/" + draft.id;
        status.textContent = "正在发送，请勿关闭页面…";
        await post(base + "/begin", { text: message, files: pending.map(file => ({ name: file.name, size: file.size })) });
        started = true;
        const total = pending.reduce((sum, file) => sum + file.size, 0);
        let sent = 0;
        progress.value = 0;
        progress.hidden = total === 0;
        for (let index = 0; index < pending.length; index++) {
            const file = pending[index];
            for (let offset = 0; offset < file.size;) {
                const part = file.slice(offset, offset + settings.chunkBytes);
                await request(base + "/files/" + index + "?offset=" + offset, { method: "POST", body: part });
                offset += part.size;
                sent += part.size;
                progress.value = sent * 100 / total;
            }
        }
        const item = await post(base + "/finish");
        items = [item, ...items.filter(x => x.id !== item.id)];
        renderHistory();
        draft = null;
        text.value = picker.value = "";
        files = [];
        selected.replaceChildren();
        selected.hidden = true;
        status.textContent = "已发送 · " + clock.format(new Date(item.expiresAt)) + " 到期";
    } catch (error) {
        if (started) await post(base + "/cancel").catch(() => {});
        if (started || error.status === 409) draft = null;
        if (!draft) await session().catch(() => {});
        status.textContent = error.message;
    } finally {
        sending = fields.disabled = false;
        progress.hidden = true;
        updateSend();
    }
};

function clearPickup() {
    lookup?.abort();
    lookup = null;
    window.clearTimeout(pickupTimer);
    pickupError.textContent = "";
    pickup.removeAttribute("aria-invalid");
    byId("vault-placeholder").hidden = false;
    byId("vault-received-text").hidden = true;
    byId("vault-note").textContent = "";
    byId("vault-expires").textContent = "";
    received.replaceChildren();
    receivedItemId = null;
    batch.reset();
}

pickup.oninput = async () => {
    pickup.value = pickup.value.replace(/[^0-9]/g, "").slice(0, 3);
    const code = pickup.value;
    clearPickup();
    if (code.length !== 3) return;
    const controller = new AbortController();
    lookup = controller;
    pickupError.textContent = "正在取件…";
    try {
        const item = await post("/pickup", { code }, controller.signal);
        if (lookup !== controller) return;
        pickupError.textContent = "";
        byId("vault-placeholder").hidden = true;
        byId("vault-received-text").hidden = !item.text;
        byId("vault-note").textContent = item.text;
        byId("vault-copy-text").textContent = "复制";
        const until = new Date(item.expiresAt);
        byId("vault-expires").textContent = clock.format(until) + " 到期";
        receivedItemId = item.id;
        received.replaceChildren(...item.files.map((file, index) => {
            const link = document.createElement("a");
            link.href = api + "/items/" + encodeURIComponent(item.id) + "/files/" + index;
            link.className = "vault-action";
            link.textContent = "下载";
            link.setAttribute("aria-label", "下载 " + file.name);
            const entry = row(file.name, size(file.size), link);
            entry.prepend(batch.checkbox(index, file.name));
            return entry;
        }));
        batch.refresh(item.maxBatchEntries);
        pickupTimer = window.setTimeout(() => {
            clearPickup();
            pickup.value = "";
            pickupError.textContent = "这次取件已过期，请重新输入口令。";
        }, Math.max(0, Math.min(15 * 60 * 1000, until.getTime() - Date.now())));
    } catch (error) {
        if (lookup !== controller) return;
        pickupError.textContent = error.message;
        pickup.setAttribute("aria-invalid", "true");
    }
};

byId("vault-copy-text").onclick = async event => {
    const button = event.currentTarget, note = byId("vault-note");
    try {
        await navigator.clipboard.writeText(note.textContent);
        button.textContent = "已复制";
    } catch {
        const range = document.createRange();
        range.selectNodeContents(note);
        const selection = window.getSelection();
        selection.removeAllRanges();
        selection.addRange(range);
        button.textContent = "请按 Ctrl+C";
    }
};

session().then(() => { byId("vault-service").hidden = true; })
    .catch(error => { byId("vault-service").textContent = error.message; });
