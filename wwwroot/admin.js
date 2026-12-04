"use strict";

import { refreshIntake, resetIntake, setIntakeUnauthorized } from "./file-cabinet.js?v=3";

const byId = id => document.getElementById(id);
const login = byId("login");
const panel = byId("panel");
const status = byId("status");
const cabinetStatus = byId("cabinet-status");
const items = byId("cabinet-items");
const retention = byId("retention");
const cabinetApi = "/api/admin/temporary-cabinet";
const json = { "Content-Type": "application/json" };
const mutation = { ...json, "X-WFQ-Cabinet": "1" };
const dateTime = new Intl.DateTimeFormat("zh-CN", { dateStyle: "short", timeStyle: "short" });

function requireLogin() {
    login.hidden = false;
    panel.hidden = true;
    items.replaceChildren();
    resetIntake();
    byId("message").textContent = "登录已过期，请重新登录。";
}
setIntakeUnauthorized(requireLogin);

function showDashboard() {
    login.hidden = true;
    panel.hidden = false;
    if (location.hash === "#external-intake") byId("external-intake").scrollIntoView({ block: "start" });
}

async function action(path, options, fallback) {
    const response = await fetch(path, { cache: "no-store", ...options });
    if (response.status === 401 && path !== "/api/admin/login") {
        requireLogin();
        throw new Error("请重新登录。");
    }
    const body = response.status === 204 ? {} : await response.json().catch(() => ({}));
    if (!response.ok) throw new Error(body.message || fallback);
    return body;
}

login.onsubmit = async event => {
    event.preventDefault();
    const message = byId("message");
    const submit = byId("login-submit");
    submit.disabled = true;
    message.textContent = "";
    try {
        await action("/api/admin/login", {
            method: "POST", headers: json,
            body: JSON.stringify({ username: byId("username").value, password: byId("password").value })
        }, "登录失败，请检查账号和密码。");
        byId("password").value = "";
        showDashboard();
        await Promise.all([refreshCabinet(), refreshIntake()]);
    } catch (error) { message.textContent = error.message; }
    finally { submit.disabled = false; }
};

byId("upload").onclick = async event => {
    const selected = byId("files").files;
    if (!selected.length) { status.textContent = "请先选择文件"; return; }
    const button = event.currentTarget;
    button.disabled = true;
    const data = new FormData();
    for (const file of selected) data.append("files", file);
    status.textContent = "正在上传，请勿关闭页面…";
    try {
        await action("/api/admin/upload?path=" + encodeURIComponent(byId("path").value), { method: "POST", body: data }, "上传失败，请检查目录权限。");
        status.textContent = "上传完成";
    } catch (error) { status.textContent = error.message; }
    finally { button.disabled = false; }
};

byId("createFolder").onclick = async () => {
    const name = byId("folderName").value.trim();
    if (!name) { status.textContent = "请输入文件夹名称"; return; }
    try {
        await action("/api/admin/folder", {
            method: "POST", headers: json, body: JSON.stringify({ path: byId("path").value, name })
        }, "创建失败，请检查名称和目录权限。");
        status.textContent = "文件夹创建完成";
    } catch (error) { status.textContent = error.message; }
};

function sizeLabel(size) {
    const units = ["B", "KB", "MB", "GB", "TB"];
    let unit = 0;
    while (size >= 1024 && unit < units.length - 1) { size /= 1024; unit++; }
    return (unit ? size.toFixed(1) : size) + " " + units[unit];
}

function showItems(data) {
    items.replaceChildren(...data.items.map(item => {
        const row = document.createElement("li");
        const info = document.createElement("div");
        const name = document.createElement("strong");
        const title = item.isText ? item.textTitle || "共享文本" : item.name;
        name.textContent = title;
        const meta = document.createElement("small");
        meta.textContent = (item.isText ? "文字" : sizeLabel(item.size)) + " · " + dateTime.format(new Date(item.expiresAt)) + " 到期";
        info.append(name, meta);
        const remove = document.createElement("button");
        remove.type = "button";
        remove.className = "admin-delete";
        remove.textContent = "删除";
        remove.setAttribute("aria-label", "删除 " + title);
        remove.onclick = async () => {
            if (!window.confirm("删除「" + title + "」？删除后不能恢复，原分享无法再打开。")) return;
            remove.disabled = true;
            try {
                await action(cabinetApi + "/items/" + encodeURIComponent(item.id), {
                    method: "DELETE", headers: { "X-WFQ-Cabinet": "1" }
                }, "删除失败，或内容已到期。");
                row.remove();
                byId("cabinet-empty").hidden = items.childElementCount > 0;
                cabinetStatus.textContent = "已删除。";
            } catch (error) { cabinetStatus.textContent = error.message; remove.disabled = false; }
        };
        row.append(info, remove);
        return row;
    }));
    byId("cabinet-empty").hidden = data.items.length > 0;
    retention.value = data.retentionMinutes;
    byId("retention-form").hidden = false;
}

async function refreshCabinet() {
    const refresh = byId("cabinet-refresh");
    refresh.disabled = true;
    cabinetStatus.textContent = "";
    try { showItems(await action(cabinetApi + "/items", {}, "无法读取文件柜。")); }
    catch (error) { cabinetStatus.textContent = error.message; }
    finally { refresh.disabled = false; }
}

byId("cabinet-refresh").onclick = refreshCabinet;
byId("retention-form").onsubmit = async event => {
    event.preventDefault();
    const save = byId("retention-save");
    save.disabled = true;
    try {
        const result = await action(cabinetApi + "/settings", {
            method: "PUT", headers: mutation, body: JSON.stringify({ retentionMinutes: retention.valueAsNumber })
        }, "保存失败。");
        retention.value = result.retentionMinutes;
        cabinetStatus.textContent = "已保存，仅对新内容生效。";
    } catch (error) { cabinetStatus.textContent = error.message; }
    finally { save.disabled = false; }
};

// A valid cookie also works when returning from the legacy private intake page.
fetch(cabinetApi + "/items", { cache: "no-store" }).then(async response => {
    if (!response.ok) return;
    const data = await response.json();
    if (login.hidden || byId("login-submit").disabled) return;
    showDashboard();
    showItems(data);
    await refreshIntake();
}).catch(() => {});
