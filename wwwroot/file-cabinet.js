"use strict";

const byId = id => document.getElementById("intake-" + id);
const apiBase = "/api/admin/file-cabinet";
const dateFormat = new Intl.DateTimeFormat("zh-CN", { dateStyle: "short", timeStyle: "short" });
const states = { active: "可投递", expired: "已到期", full: "已达上限" };
const workspace = document.getElementById("external-intake");
const fileList = byId("file-list");
const linkList = byId("link-list");
let currentPath = "/";
let nextOffset = null;
let busy = false;
let shownLinkId = null;
let onUnauthorized;

function notice(message, error = false) {
    const element = byId("notice");
    element.classList.toggle("error", error);
    element.textContent = message;
}

async function api(path, data) {
    const options = data === undefined ? {} : {
        method: "POST",
        headers: { "Content-Type": "application/json", "X-WFQ-File-Cabinet": "1" },
        body: JSON.stringify(data)
    };
    const response = await fetch(apiBase + path, { cache: "no-store", ...options });
    if (response.status === 401) {
        onUnauthorized();
        throw new Error("请重新登录管理后台。");
    }
    if (response.status === 204) return;
    const value = await response.json().catch(() => null);
    if (!response.ok || value === null) throw new Error(value?.message || "文件柜请求失败，请重试。");
    return value;
}

function operate(action) {
    return async event => {
        event?.preventDefault();
        if (busy) return;
        busy = true;
        workspace.setAttribute("aria-busy", "true");
        notice("");
        try {
            await action();
        } catch (error) {
            notice(error instanceof TypeError ? "网络请求失败，请重试。" : error.message, true);
        } finally {
            busy = false;
            workspace.removeAttribute("aria-busy");
        }
    };
}

function button(text, action) {
    const element = document.createElement("button");
    element.type = "button";
    element.className = "ghost";
    element.textContent = text;
    element.addEventListener("click", operate(action));
    return element;
}

function formatSize(bytes) {
    if (bytes === null) return "—";
    let unit = 0;
    const units = ["B", "KB", "MB", "GB", "TB"];
    while (bytes >= 1024 && unit < units.length - 1) {
        bytes /= 1024;
        unit++;
    }
    return `${unit ? bytes.toFixed(1) : bytes} ${units[unit]}`;
}

async function listFiles(path) {
    const data = await api("/items?path=" + encodeURIComponent(path));
    currentPath = data.path;
    const breadcrumb = byId("path");
    const parts = currentPath.split("/").filter(Boolean);
    breadcrumb.replaceChildren(button("全部文件", () => listFiles("/")));
    let prefix = "";
    for (const part of parts) {
        prefix += "/" + part;
        const segmentPath = prefix;
        breadcrumb.append("›", button(part, () => listFiles(segmentPath)));
    }
    fileList.replaceChildren();
    for (const item of data.items) {
        const row = fileList.insertRow();
        const first = row.insertCell();
        if (item.isDirectory) {
            first.append(button(item.name, () => listFiles(item.path)));
        } else {
            const link = document.createElement("a");
            link.textContent = item.name;
            link.href = apiBase + "/download?path=" + encodeURIComponent(item.path);
            link.setAttribute("download", "");
            first.append(link);
        }
        row.insertCell().textContent = formatSize(item.size);
        row.insertCell().textContent = dateFormat.format(new Date(item.modifiedAt));
        const actions = row.insertCell();
        if (!item.isDirectory) {
            const remove = button("删除", async () => {
                if (!window.confirm("删除已收文件「" + item.name + "」？删除后不能从这里恢复。")) return;
                remove.disabled = true;
                try {
                    await api("/items/delete", { path: item.path, size: item.size, modifiedAt: item.modifiedAt });
                    row.remove();
                    byId("empty").hidden = fileList.rows.length > 0;
                    notice("文件已删除。");
                } finally {
                    remove.disabled = false;
                }
            });
            remove.classList.add("danger");
            remove.setAttribute("aria-label", "删除 " + item.name);
            actions.append(remove);
        }
    }
    byId("empty").hidden = data.items.length > 0;
}

function showLink(link) {
    shownLinkId = link.id;
    byId("created-url").value = link.url;
    byId("link-result").hidden = false;
}

function hideLink() {
    shownLinkId = null;
    byId("created-url").value = "";
    byId("link-result").hidden = true;
}

async function copyLink() {
    const field = byId("created-url");
    try {
        await navigator.clipboard.writeText(field.value);
        notice("已复制收件链接。");
    } catch {
        field.focus();
        field.select();
        notice("链接已选中，请按 Ctrl+C 复制。");
    }
}

function linkRow(link) {
    const row = document.createElement("li");
    row.className = "link-row";
    const description = document.createElement("div");
    const title = document.createElement("strong");
    title.textContent = link.name;
    const meta = document.createElement("p");
    meta.className = "muted link-meta";
    const expires = link.expiresAt ? dateFormat.format(new Date(link.expiresAt)) + " 到期" : "无到期时间";
    meta.textContent = `${link.path} · ${states[link.state]} · ${expires} · ${link.usedTokens}/${link.maxTokens || "不限"} 次`;
    description.append(title, meta);
    const actions = document.createElement("div");
    actions.className = "link-actions";
    actions.append(button("查看文件", async () => {
        await listFiles(link.path);
        byId("inbox-title").scrollIntoView({ block: "nearest" });
    }));
    if (link.url) actions.append(button("复制", async () => {
        showLink(link);
        await copyLink();
    }));
    const revoke = button("撤回", async () => {
        if (!window.confirm(`撤回「${link.name}」？链接将失效，已收文件保留。`)) return;
        await api("/links/revoke", { id: link.id });
        if (shownLinkId === link.id) hideLink();
        await listLinks();
        notice("链接已撤回。");
    });
    revoke.className = "danger";
    actions.append(revoke);
    row.append(description, actions);
    return row;
}

async function listLinks(offset = 0) {
    const data = await api("/links?offset=" + offset);
    if (offset === 0) linkList.replaceChildren();
    linkList.append(...data.items.map(linkRow));
    nextOffset = data.nextOffset;
    byId("no-links").hidden = linkList.childElementCount > 0 || nextOffset !== null;
    byId("more-links").hidden = nextOffset === null;
}

export const refreshIntake = operate(async () => {
    hideLink();
    // The file browser and link list can recover independently.
    const [files, links] = await Promise.allSettled([listFiles(currentPath), listLinks()]);
    byId("folder-form").hidden = files.status !== "fulfilled";
    byId("link-fields").disabled = links.status !== "fulfilled";
    const failure = [files, links].find(result => result.status === "rejected");
    if (failure) throw failure.reason;
});

export function resetIntake() {
    currentPath = "/";
    nextOffset = null;
    byId("path").replaceChildren();
    fileList.replaceChildren();
    linkList.replaceChildren();
    byId("folder-form").reset();
    byId("link-form").reset();
    byId("folder-form").hidden = true;
    byId("link-fields").disabled = true;
    for (const id of ["empty", "no-links", "more-links"]) byId(id).hidden = true;
    hideLink();
    notice("");
}

export function setIntakeUnauthorized(handler) {
    onUnauthorized = handler;
}

byId("refresh").addEventListener("click", refreshIntake);
byId("use-folder").addEventListener("click", () => { byId("destination").value = currentPath; });
byId("folder-form").addEventListener("submit", operate(async () => {
    const field = byId("folder-name");
    const folder = await api("/folders", { path: currentPath, name: field.value.trim() });
    field.value = "";
    await listFiles(folder.path);
    byId("destination").value = folder.path;
    notice("文件夹已创建，并选为保存目录。");
}));
byId("link-form").addEventListener("submit", operate(async () => {
    const name = byId("link-name");
    const link = await api("/links", {
        name: name.value.trim(), path: byId("destination").value,
        validHours: byId("valid-hours").valueAsNumber, maxFiles: byId("max-files").valueAsNumber
    });
    showLink(link);
    name.value = "";
    notice("收件链接已生成。");
    await listLinks();
}));
byId("copy-created").addEventListener("click", operate(copyLink));
byId("more-links").addEventListener("click", operate(() => listLinks(nextOffset)));
