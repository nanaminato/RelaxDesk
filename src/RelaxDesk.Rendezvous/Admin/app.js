"use strict";
const el = id => document.getElementById(id);
let pending, timer;

function clearSecret() {
    el("secret").hidden = true;
    el("value").textContent = "";
}
function clearReview() {
    pending = null;
    el("review").hidden = true;
    el("fingerprint").textContent = "";
}
function lock() {
    clearSecret();
    clearReview();
    el("login").hidden = false;
    el("panel").hidden = el("logout").hidden = true;
    el("invites").replaceChildren();
    el("viewers").replaceChildren();
    el("inspect").reset();
}
async function api(action, id = "", fingerprint = "", credentials = null) {
    const response = await fetch(credentials ? "/admin/login" : "/admin/manage", {
        method: "POST", headers: { "Content-Type": "application/json", "X-RelaxDesk-Admin": "1" },
        body: JSON.stringify(credentials || { action, id, fingerprint }), redirect: "error"
    });
    if (response.status === 401) {
        lock();
        throw Error(credentials ? "账号、密码或初始化凭证无效。" : "请登录管理后台。");
    }
    if (response.status === 429) throw Error("操作过于频繁，请稍后再试。");
    if (response.status === 409) throw Error("申请已失效或设备无法授权，请重新核对。");
    if (!response.ok) throw Error("操作失败，请检查管理入口和服务器状态。");
    clearTimeout(timer);
    timer = setTimeout(lock, 15 * 60 * 1000);
    if (response.status !== 204) return response.json();
}
function bind(node, fn, event = "click") {
    node.addEventListener(event, async e => {
        e.preventDefault();
        el("notice").textContent = "";
        const button = e.submitter || node;
        button.disabled = true;
        try { await fn(); }
        catch (error) { el("notice").textContent = error.message; }
        finally { button.disabled = false; }
    });
}
function list(container, entries, label, action, format) {
    container.replaceChildren();
    if (!entries.length) container.textContent = "暂无记录";
    for (const item of entries) {
        const row = document.createElement("div");
        row.className = "entry";
        const text = document.createElement("span");
        text.textContent = format(item);
        const button = document.createElement("button");
        button.textContent = label;
        bind(button, async () => {
            if (!confirm(label + "？\n" + text.textContent)) return;
            await api(action, item.id);
            clearSecret();
            await refresh();
        });
        row.append(text, button);
        container.append(row);
    }
}
async function refresh() {
    const data = await api("overview");
    el("login").hidden = true;
    el("panel").hidden = el("logout").hidden = false;
    el("server").textContent = "服务器 ID  " + data.server;
    el("policy").textContent = (data.disabled ? "已禁用中继" : data.restricted ? "中继需要授权" : "中继开放，撤销不会阻止匿名连接") +
        "  ·  访客 P2P " + (data.guest ? "开启" : "关闭");
    list(el("invites"), data.invites, "废止", "withdraw", i =>
        i.id.slice(0, 12) + "…  到期 " + new Date(i.expires * 1000).toLocaleString());
    list(el("viewers"), data.viewers, "撤销授权", "revoke", v =>
        new Date(v.issued).toLocaleString() + "  ·  " + v.fingerprint);
}
bind(el("credentials"), async () => {
    const form = el("credentials");
    const values = Object.fromEntries(new FormData(form));
    form.reset();
    await api("", "", "", values);
    await refresh();
}, "submit");
bind(el("refresh"), refresh);
bind(el("logout"), async () => { try { await api("logout"); } finally { lock(); } });
bind(el("issue"), async () => {
    clearSecret();
    const result = await api("issue");
    el("value").textContent = result.code;
    el("secret").hidden = false;
    await refresh();
});
bind(el("copy"), async () => {
    await navigator.clipboard.writeText(el("value").textContent);
    el("notice").textContent = "邀请码已复制。";
});
bind(el("hide"), clearSecret);
el("inspect").addEventListener("input", clearReview);
bind(el("inspect"), async () => {
    clearReview();
    const code = new FormData(el("inspect")).get("code").toUpperCase();
    const result = await api("inspect", code);
    if (new FormData(el("inspect")).get("code").toUpperCase() !== code) return;
    pending = { code, fingerprint: result.fingerprint };
    el("fingerprint").textContent = pending.fingerprint;
    el("review").hidden = false;
}, "submit");
for (const action of ["approve", "reject"]) bind(el(action), async () => {
    const selected = pending;
    clearReview();
    if (!selected) return;
    await api(action, selected.code, selected.fingerprint);
    el("inspect").reset();
    el("notice").textContent = action === "approve" ? "已授权，请返回 Viewer。" : "已拒绝此申请。";
    await refresh();
});
window.addEventListener("pagehide", lock);
refresh().catch(error => { if (error.message !== "请登录管理后台。") el("notice").textContent = error.message; });
