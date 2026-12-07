"use strict";

import { createBatchSelection } from "./cabinet-batch.js?v=1";

const api = "/api/temporary-cabinet";
const byId = id => document.getElementById(id);
const workspace = byId("cabinet-workspace");
const list = byId("shared-items");
const textList = byId("shared-texts");
const fileList = byId("shared-files");
const fileInput = byId("file-input");
const textInput = byId("text-input");
const subjectInput = byId("text-subject");
const drop = byId("drop-area");
const choose = byId("choose-files");
const send = byId("send-text");
const uploadProgress = byId("upload-progress");
const encoder = new TextEncoder();
const decoder = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true });
const formats = { text: "TXT", yaml: "YAML", markdown: "Markdown", json: "JSON" };
const extensions = { text: "txt", yaml: "yaml", markdown: "md", json: "json" };
const fileFormats = { txt: "text", yaml: "yaml", yml: "yaml", md: "markdown", markdown: "markdown", json: "json" };
const code = byId("preview-code");
const frame = byId("code-frame");
const expand = byId("expand-text");
const previewState = byId("preview-state");
const formatBadge = byId("preview-format");
const copyLabel = byId("copy-label");
const timeLabel = new Intl.DateTimeFormat("zh-CN", { hour: "2-digit", minute: "2-digit", second: "2-digit", hour12: false });
let selection = null;
let previewVersion = 0;
let copyTimer;
let limits;
let uploading = false;
let sending = false;
let loadVersion = 0;
let serverOffset = 0;
const batch = createBatchSelection(byId("shared-tools"), list, keys => {
    const query = new URLSearchParams();
    keys.forEach(id => query.append("id", id));
    return api + "/batch?" + query;
}, showEmpty);

function notice(message, error = false) {
    const box = byId("notice");
    box.textContent = message;
    box.classList.toggle("error", error);
}

async function request(path, options = {}) {
    const response = await fetch(api + path, { cache: "no-store", ...options });
    const data = await response.json().catch(() => ({}));
    if (!response.ok) throw new Error(data.message || "暂时无法连接文件柜。");
    return data;
}

function sizeLabel(bytes) {
    if (bytes < 1024) return bytes + " B";
    if (bytes < 1048576) return (bytes / 1024).toFixed(1) + " KB";
    if (bytes >= 1073741824) return (bytes / 1073741824).toFixed(1) + " GB";
    return (bytes / 1048576).toFixed(1) + " MB";
}

function itemFormat(item) {
    if (item.isText) return Object.hasOwn(formats, item.textFormat) ? item.textFormat : "text";
    const extension = item.name.split(".").pop().toLowerCase();
    return item.name.includes(".") && Object.hasOwn(fileFormats, extension) ? fileFormats[extension] : null;
}

function canPreview(item) {
    return item.isText || Boolean(itemFormat(item)) && item.size <= limits.maxTextBytes;
}

function itemName(item) {
    return item.isText ? item.textTitle || "共享文本" : item.name;
}

function guessFormat(text) {
    const trimmed = text.trim();
    if (trimmed[0] === "{" || trimmed[0] === "[") {
        try { JSON.parse(trimmed); return "json"; } catch { /* not JSON */ }
    }
    const firstLines = trimmed.slice(0, 8192);
    if (/^ {0,3}(?:~{3,}|[\x60]{3,})\S*/m.test(firstLines)) return "markdown";
    const yamlKeys = firstLines.match(/^[ \t]*(?:- +)?[A-Za-z_][\w.-]*:(?:[ \t]+|$)/gm);
    if (yamlKeys?.length >= 2 || yamlKeys?.length && /^---[ \t]*$/m.test(firstLines)) return "yaml";
    return /^ {0,3}(?:#{1,6}[ \t]+\S|>[ \t]+\S)|\[[^\]\r\n]+\]\([^\r\n)]+\)/m.test(firstLines) ? "markdown" : "text";
}

function showEmpty(query, count) {
    byId("text-group").hidden = !textList.querySelector("li:not([hidden])");
    byId("file-group").hidden = !fileList.querySelector("li:not([hidden])");
    const empty = byId("empty-items");
    empty.hidden = count > 0;
    empty.textContent = query ? "没有匹配的共享内容。" : "暂无共享内容。";
}

function setBadge(element, format) {
    element.textContent = formats[format];
    element.dataset.format = format;
}

function setSelectionStyle() {
    for (const button of list.querySelectorAll(".text-select")) {
        button.setAttribute("aria-pressed", String(button.closest("li").dataset.id === selection?.id));
    }
}

function setExpanded(expanded) {
    frame.classList.toggle("is-expanded", expanded);
    expand.setAttribute("aria-expanded", String(expanded));
    expand.textContent = expanded ? "收起" : "展开全文";
}

expand.onclick = () => setExpanded(expand.getAttribute("aria-expanded") !== "true");

function clearPreview(message = "选择一条文本，在这里查看全文。") {
    previewVersion++;
    selection = null;
    setExpanded(false);
    frame.hidden = true;
    formatBadge.hidden = true;
    code.replaceChildren();
    previewState.textContent = message;
    previewState.hidden = false;
    setSelectionStyle();
}

function renderSource(text, format) {
    // Bound optional styling; even large code blocks are displayed in full.
    if (format === "text" || text.length > 65536) { code.textContent = text; return; }
    const tokens = {
        yaml: /(?<comment>^[ \t]*#[^\r\n]*)|(?<key>^[ \t]*(?:-[ \t]+)?[A-Za-z_][\w.-]*(?=:[ \t]|:$))|(?<literal>:[ \t]+(?:true|false|null|[+-]?\d+(?:\.\d+)?)(?=[ \t]*(?:#|$)))/gm,
        json: /(?<key>"(?:[^"\\\r\n]|\\.)*"(?=\s*:))|(?<literal>"(?:[^"\\\r\n]|\\.)*"|\b(?:true|false|null)\b|-?\b\d+(?:\.\d+)?(?:e[+-]?\d+)?)/gi,
        markdown: /(?<key>^ {0,3}(?:#{1,6}[ \t][^\r\n]*|>[^\r\n]*))|(?<literal>^ {0,3}(?:[\x60]{3,}|~{3,})[^\r\n]*|[\x60][^\x60\r\n]+[\x60])/gm
    };
    const parts = document.createDocumentFragment();
    let offset = 0;
    let count = 0;
    for (const match of text.matchAll(tokens[format])) {
        if (++count > 2400) break;
        parts.append(text.slice(offset, match.index));
        const span = document.createElement("span");
        span.className = match.groups.comment ? "token-comment" : match.groups.key ? "token-key" : "token-literal";
        span.textContent = match[0];
        parts.append(span);
        offset = match.index + match[0].length;
    }
    parts.append(text.slice(offset));
    code.replaceChildren(parts);
}

async function viewText(item, knownText) {
    const version = ++previewVersion;
    selection = { id: item.id, expiry: Date.parse(item.expiresAt), text: null, item };
    setSelectionStyle();
    setExpanded(false);
    formatBadge.hidden = true;
    frame.hidden = true;
    code.replaceChildren();
    previewState.textContent = "正在读取…";
    previewState.hidden = false;
    clearTimeout(copyTimer);
    copyLabel.textContent = "复制";
    const target = "/items/" + encodeURIComponent(item.id);
    if (knownText === undefined && matchMedia("(max-width: 760px)").matches)
        byId("preview-tray").scrollIntoView({ block: "nearest" });
    try {
        let text = knownText;
        if (text === undefined && item.isText) text = (await request(target + "/text")).text;
        if (text === undefined) {
            const response = await fetch(api + target + "/file", { cache: "no-store" });
            if (!response.ok) throw new Error("文件不存在或已到期。");
            try { text = decoder.decode(await response.arrayBuffer()); }
            catch { throw new Error("无法预览，请下载文件后按原编码打开。"); }
        }
        if (version !== previewVersion) return;
        if (selection.expiry <= Date.now() + serverOffset) { clearPreview("这条文本已到期。"); return; }
        const format = item.isText && !item.textFormat ? guessFormat(text) : itemFormat(item);
        selection.text = text;
        selection.format = format;
        byId("preview-name").textContent = itemName(item);
        setBadge(formatBadge, format);
        renderSource(text, format);
        previewState.hidden = true;
        formatBadge.hidden = false;
        frame.hidden = false;
        byId("preview-scroll").scrollTo(0, 0);
    } catch (error) {
        if (version === previewVersion) clearPreview(error.message);
    }
}

function copyFallback(text) {
    const range = document.createRange();
    range.selectNodeContents(code);
    window.getSelection().removeAllRanges();
    window.getSelection().addRange(range);
    const plain = event => {
        event.clipboardData.setData("text/plain", text);
        event.preventDefault();
    };
    document.addEventListener("copy", plain);
    try { return document.execCommand("copy"); }
    catch { return false; }
    finally { document.removeEventListener("copy", plain); }
}

byId("copy-text").onclick = async () => {
    if (!selection || selection.text === null) return;
    if (selection.expiry <= Date.now() + serverOffset) { clearPreview("这条文本已到期。"); return; }
    const { text } = selection;
    const version = previewVersion;
    let copied = false;
    if (navigator.clipboard) {
        try { await navigator.clipboard.writeText(text); copied = true; } catch { /* HTTP or browser restrictions */ }
    }
    if (version !== previewVersion) return;
    if (!copied) copied = copyFallback(text);
    copyLabel.textContent = copied ? "已复制" : "请按 Ctrl+C";
    clearTimeout(copyTimer);
    copyTimer = setTimeout(() => { copyLabel.textContent = "复制"; }, 2500);
};

function downloadName(item, format) {
    const clean = itemName(item).replace(/[<>:"/\\|?*]/g, "_")
        .replace(/\.(?:txt|yaml|yml|markdown|md|json)$/i, "").replace(/^[ .]+|[ .]+$/g, "") || "共享文本";
    const reserved = /^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])(?:[ .]|$)/i.test(clean);
    return (reserved ? "_" : "") + clean + "." + extensions[format];
}

byId("save-text").onclick = () => {
    if (!selection || selection.text === null) return;
    if (selection.expiry <= Date.now() + serverOffset) { clearPreview("这条文本已到期。"); return; }
    const { item, format, text } = selection;
    const anchor = document.createElement("a");
    if (item.isText) {
        const url = URL.createObjectURL(new Blob([text], { type: "application/octet-stream" }));
        anchor.href = url;
        anchor.download = downloadName(item, format);
        setTimeout(() => URL.revokeObjectURL(url), 30_000);
    } else {
        anchor.href = api + "/items/" + encodeURIComponent(item.id) + "/file";
        anchor.download = "";
    }
    document.body.append(anchor);
    anchor.click();
    anchor.remove();
};

function updateTimes() {
    const now = Date.now() + serverOffset;
    for (const row of list.querySelectorAll("li")) {
        const ms = Number(row.dataset.expiry) - now;
        if (ms <= 0) {
            row.remove();
        } else {
            row.querySelector("time").textContent = "剩余 " + Math.ceil(ms / 60000) + " 分钟";
        }
    }
    if (selection?.expiry <= now) clearPreview("这条文本已到期。");
    batch.refresh(limits?.maxBatchEntries);
}

function makeRow(item) {
    const entry = document.createElement("li");
    entry.dataset.id = item.id;
    entry.dataset.expiry = String(Date.parse(item.expiresAt));
    const row = document.createElement("div");
    row.className = "item-row";
    const previewable = canPreview(item);
    const info = document.createElement(previewable ? "button" : "div");
    info.className = "item-copy";
    if (previewable) {
        info.type = "button";
        info.classList.add("text-select");
        info.setAttribute("aria-controls", "preview-tray");
        info.setAttribute("aria-pressed", String(item.id === selection?.id));
        info.onclick = () => viewText(item);
    }
    const heading = document.createElement("span");
    heading.className = "item-heading";
    const format = itemFormat(item);
    if (format) {
        const badge = document.createElement("span");
        badge.className = "format-badge";
        setBadge(badge, format);
        heading.append(badge);
    }
    const name = document.createElement("strong");
    name.textContent = itemName(item);
    heading.append(name);
    const meta = document.createElement("span");
    meta.className = "item-meta";
    const time = document.createElement("time");
    time.dateTime = item.expiresAt;
    meta.append(sizeLabel(item.size), " · ", timeLabel.format(Date.parse(item.createdAt)), " · ", time);
    info.append(heading, meta);
    const target = "/items/" + encodeURIComponent(item.id);
    row.append(batch.checkbox(item.id, itemName(item)), info);
    if (!item.isText) {
        const download = document.createElement("a");
        download.className = "quiet";
        download.href = api + target + "/file";
        download.download = "";
        download.textContent = "下载";
        row.append(download);
    }
    entry.append(row);
    return entry;
}

async function refreshItems(quiet = false) {
    const version = ++loadVersion;
    try {
        const data = await request("/items");
        if (version !== loadVersion) return;
        limits = data;
        serverOffset = Date.parse(data.serverTime) - Date.now();
        const signature = data.items.map(x => x.id).join(",");
        if (list.dataset.signature !== signature) {
            const texts = [], files = [];
            for (const item of data.items) (canPreview(item) ? texts : files).push(makeRow(item));
            textList.replaceChildren(...texts);
            fileList.replaceChildren(...files);
            list.dataset.signature = signature;
            if (selection && !data.items.some(item => item.id === selection.id))
                clearPreview("这条文本已到期或被删除。");
        }
        workspace.hidden = false;
        byId("expiry-badge").textContent = "内网共享 · 新内容保留 " + data.retentionMinutes + " 分钟";
        byId("file-hint").textContent = "也可以拖到这里";
        updateTimes();
    } catch (error) {
        if (version === loadVersion && (!quiet || workspace.hidden)) notice(error.message, true);
    }
}

function sendPart(path, part, sent, total, fileName) {
    return new Promise((resolve, reject) => {
        const xhr = new XMLHttpRequest();
        xhr.open("POST", api + path);
        xhr.setRequestHeader("X-WFQ-Cabinet", "1");
        if (fileName) xhr.setRequestHeader("X-WFQ-File-Name", encodeURIComponent(fileName));
        xhr.setRequestHeader("Content-Type", "application/octet-stream");
        xhr.upload.onprogress = event => {
            if (event.lengthComputable) uploadProgress.value = total ? (sent + event.loaded) / total * 100 : 100;
        };
        xhr.onload = () => {
            let data;
            try { data = JSON.parse(xhr.responseText); } catch { }
            if (xhr.status >= 200 && xhr.status < 300 && data) resolve(data);
            else reject(new Error(data?.message || "上传失败，请重试。"));
        };
        xhr.onerror = () => reject(new Error("网络中断，请重试。"));
        xhr.send(part);
    });
}

async function uploadOne(file) {
    const chunkBytes = limits.chunkBytes;
    if (file.size <= chunkBytes) return sendPart("/files", file, 0, file.size, file.name);
    const headers = { "X-WFQ-Cabinet": "1", "Content-Type": "application/json" };
    const upload = await request("/uploads", {
        method: "POST", headers, body: JSON.stringify({ name: file.name, size: file.size })
    });
    const path = "/uploads/" + encodeURIComponent(upload.id);
    try {
        for (let offset = 0; offset < file.size;) {
            const end = Math.min(file.size, offset + chunkBytes);
            const result = await sendPart(path + "/chunks?offset=" + offset, file.slice(offset, end), offset, file.size);
            if (result.offset !== end || result.complete !== (end === file.size))
                throw new Error("服务器返回的上传进度不一致。");
            offset = end;
        }
        uploadProgress.value = 100;
    } catch (error) {
        fetch(api + path + "/cancel", { method: "POST", headers, keepalive: true }).catch(() => {});
        throw error;
    }
}

async function sendFiles(files) {
    if (!limits || !files.length || uploading) return;
    uploading = true;
    choose.disabled = true;
    byId("transfer").hidden = false;
    const failures = [];
    let uploaded = 0;
    for (const file of files) {
        byId("transfer-label").textContent = file.name;
        uploadProgress.value = 0;
        try {
            await uploadOne(file);
            uploaded++;
        } catch (error) { failures.push(file.name + "：" + error.message); }
    }
    uploading = false;
    choose.disabled = false;
    byId("transfer").hidden = true;
    fileInput.value = "";
    notice(failures.length ? "已发送 " + uploaded + " 个文件。" + failures[0] : "文件已发送。", failures.length > 0);
    if (uploaded) await refreshItems();
}

choose.onclick = () => fileInput.click();
fileInput.onchange = () => sendFiles([...fileInput.files]);
drop.ondragover = event => { event.preventDefault(); drop.classList.add("dragging"); };
drop.ondragleave = () => drop.classList.remove("dragging");
drop.ondrop = event => {
    event.preventDefault();
    drop.classList.remove("dragging");
    sendFiles([...event.dataTransfer.files]);
};
byId("text-form").onsubmit = async event => {
    event.preventDefault();
    if (!limits || sending) return;
    if (!textInput.value.trim()) { notice("请先输入或粘贴文字。", true); return; }
    if (encoder.encode(textInput.value).length > limits.maxTextBytes) {
        notice("文字最多 " + sizeLabel(limits.maxTextBytes) + "，更长的内容请作为文件上传。", true);
        return;
    }
    sending = true;
    send.disabled = true;
    try {
        const value = textInput.value;
        const subject = subjectInput.value;
        const mode = byId("text-format").value;
        const format = mode === "auto" ? guessFormat(value) : mode;
        const headers = { "X-WFQ-Cabinet": "1", "X-WFQ-Text-Format": format, "Content-Type": "text/plain; charset=utf-8" };
        if (subject.trim()) headers["X-WFQ-Text-Title"] = encodeURIComponent(subject.trim());
        const posted = await request("/texts", {
            method: "POST", headers, body: value
        });
        if (textInput.value === value) textInput.value = "";
        if (subjectInput.value === subject) subjectInput.value = "";
        notice("文字已发送。");
        await refreshItems();
        if ([...textList.children].some(row => row.dataset.id === posted.id)) await viewText(posted, value);
    } catch (error) { notice(error.message, true); }
    finally { sending = false; send.disabled = false; }
};
byId("refresh-items").onclick = () => refreshItems();
document.addEventListener("visibilitychange", () => { if (!document.hidden) refreshItems(true); });
setInterval(() => { updateTimes(); if (!document.hidden) refreshItems(true); }, 15000);
refreshItems();
