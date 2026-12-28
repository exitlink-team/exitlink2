"use strict";
const byId = id => document.getElementById(id);
const value = id => byId(id).value.trim();
const form = byId("wizard");
const pages = [...form.querySelectorAll("section")];
const steps = [...document.querySelectorAll("ol li")];
const protocols = ["vless", "vmess", "socks", "http", "https"];
const enabled = id => byId(id + "Enabled").checked;
const port = id => Number(value(id + "Port"));
const next = byId("next");
const ACCOUNT = 1, ADDRESS = 2, PROTOCOLS = 3, REALITY = 4, REVIEW = 5;
let step = ACCOUNT;

function syncFields() {
    for (const id of protocols) byId(id + "Port").required = enabled(id);
    byId("socksNote").hidden = !(enabled("socks") || enabled("http") || enabled("https"));
    byId("httpsNote").hidden = !enabled("https");
    byId("manual").hidden = byId("privateKey").disabled = !byId("manualKey").checked;
    steps[REALITY - 1].hidden = !enabled("vless");
    const total = enabled("vless") ? REVIEW : REVIEW - 1;
    byId("position").textContent = `步骤 ${Math.min(step, total)} / ${total}`;
}

function show(number) {
    step = number;
    syncFields();
    byId("error").hidden = true;
    pages.forEach((section, i) => section.hidden = i + 1 !== step);
    steps.forEach((item, i) => {
        item.classList.toggle("done", i + 1 < step);
        if (i + 1 === step) item.setAttribute("aria-current", "step");
        else item.removeAttribute("aria-current");
    });
    if (step === ADDRESS && hostRevision === 0 && !value("publicHost")) void detectHost();
    if (step === REALITY && realityRevision === 0 && !value("target") && !value("serverNames")) void detectReality();
    if (step === REVIEW) review();
    byId("back").hidden = step === ACCOUNT;
    next.textContent = step === REVIEW ? "完成初始化" : "下一步";
    pages[step - 1].querySelector("h1").focus();
}

function review() {
    const summary = byId("summary");
    summary.replaceChildren();
    function row(label, text) {
        const term = document.createElement("dt"), detail = document.createElement("dd");
        term.textContent = label;
        detail.textContent = text;
        summary.append(term, detail);
    }
    row("管理员", value("username"));
    row("对外地址", value("publicHost"));
    const names = { vless: "VLESS", vmess: "VMess", socks: "SOCKS5", http: "HTTP", https: "HTTPS" };
    row("入站协议", protocols.filter(enabled).map(id => `${names[id]} :${port(id)}`).join(" · "));
    if (enabled("vless")) {
        row("密钥", byId("manualKey").checked ? "使用已有私钥" : "自动生成");
        row("目标地址", value("target"));
        row("Server Names", value("serverNames"));
    }
}

function requestBody() {
    const body = {
        username: value("username"), password: byId("password").value,
        confirmPassword: byId("confirmPassword").value, publicHost: value("publicHost"),
        createDirect: byId("createDirect").checked
    };
    for (const id of protocols) {
        body[id + "Enabled"] = enabled(id);
        if (enabled(id)) body[id + "Port"] = port(id);
    }
    if (enabled("vless")) {
        body.target = value("target");
        body.serverNames = value("serverNames");
        body.manualKey = byId("manualKey").checked;
        if (body.manualKey) body.privateKey = value("privateKey");
    }
    return body;
}

function error(message) {
    byId("error").textContent = message;
    byId("error").hidden = false;
}

async function request(handler, fields = {}) {
    const response = await fetch(`/setup?handler=${handler}`, {
        method: "POST",
        headers: { "Content-Type": "application/json", RequestVerificationToken: form.elements.__RequestVerificationToken.value },
        body: JSON.stringify(fields)
    });
    if (response.status === 404) location.replace("/");
    return { ok: response.ok, data: await response.json().catch(() => null) };
}

async function finish() {
    byId("error").hidden = true;
    form.inert = true;
    try {
        const { ok, data } = await request("Finish", requestBody());
        form.inert = false;
        if (data && ok) return data;
        if (data?.step && data.step !== step) show(data.step);
        error(data?.error || "页面已过期或请求无效，请刷新后重试。");
    } catch {
        error("无法连接面板，请检查网络后重试。");
    } finally {
        form.inert = false;
    }
}

form.addEventListener("change", syncFields);
const presets = form.querySelectorAll(".reality-targets [data-host]");
const realityStatus = byId("realityStatus");
const realityHint = realityStatus.textContent;
let realityRevision = 0;

function syncPreset() {
    // 手动选站或编辑任一字段后，忽略尚未返回的检测结果。
    realityRevision++;
    for (const button of presets) {
        const host = button.dataset.host;
        button.setAttribute("aria-pressed", value("target") === `${host}:443` && value("serverNames") === host);
    }
    realityStatus.textContent = realityHint;
}

function selectPreset(host) {
    byId("target").value = `${host}:443`;
    byId("target").dataset.previous = host;
    byId("serverNames").value = host;
    byId("error").hidden = true;
    syncPreset();
}

async function detectReality() {
    const button = byId("detectReality");
    const revision = ++realityRevision;
    byId("error").hidden = true;
    button.disabled = true;
    button.textContent = "检测中…";
    realityStatus.textContent = "正在从服务器检测各站点，最多需要 5 秒…";
    const { ok, data: match } = await request("DetectReality").catch(() => ({ ok: false }));
    button.disabled = false;
    button.textContent = "自动检测";
    if (revision !== realityRevision) return;
    realityStatus.textContent = realityHint;
    if (step !== REALITY) return;
    if (ok && match?.site) {
        selectPreset(match.site.host);
        realityStatus.textContent = `已选择 ${match.site.name}，连接耗时 ${match.milliseconds} ms。可继续手动修改。`;
    } else {
        realityStatus.textContent = match?.error || "检测失败，请手动填写或重新检测。";
    }
}

for (const button of presets) button.onclick = () => selectPreset(button.dataset.host);
byId("detectReality").onclick = detectReality;
byId("target").addEventListener("input", syncPreset);
byId("serverNames").addEventListener("input", syncPreset);
byId("target").addEventListener("change", () => {
    const name = value("target").replace(/:443$/, "");
    if (!value("serverNames") || value("serverNames") === byId("target").dataset.previous)
        byId("serverNames").value = name;
    byId("target").dataset.previous = name;
    syncPreset();
});
const publicHost = byId("publicHost");
const hostStatus = byId("hostStatus");
const hostHint = hostStatus.textContent;
let hostRevision = 0;
publicHost.addEventListener("input", () => {
    hostRevision++;
    hostStatus.textContent = hostHint;
});

async function detectHost() {
    const button = byId("detect");
    const revision = ++hostRevision;
    button.disabled = true;
    button.textContent = "检测中…";
    hostStatus.textContent = "正在查询服务器公网 IP，也可以直接输入域名或 IP。";
    try {
        const { ok, data } = await request("Detect");
        // 用户可能已输入、清空或切换了域名，迟到的结果不能覆盖手动修改。
        if (revision !== hostRevision) return;
        if (ok && data?.host) {
            publicHost.value = data.host;
            hostStatus.textContent = "已填入服务器公网 IP。请确认客户端能访问该地址，也可以改用域名。";
        } else {
            hostStatus.textContent = data?.error || "未检测到公网 IP，请手动填写。";
        }
    } catch {
        if (revision === hostRevision) hostStatus.textContent = "检测失败，请手动填写或重新检测。";
    } finally {
        button.disabled = false;
        button.textContent = "重新检测";
    }
}
byId("detect").onclick = detectHost;
byId("back").onclick = () => show(step === REVIEW && !enabled("vless") ? PROTOCOLS : step - 1);
form.onsubmit = async event => {
    event.preventDefault();
    if (form.inert) return;
    // 允许先编辑端口再勾选协议；仅校验本次要保存的端口。
    const inputs = step === PROTOCOLS
        ? protocols.filter(enabled).map(id => byId(id + "Port"))
        : pages[step - 1].querySelectorAll("input");
    for (const input of inputs) {
        if (!input.reportValidity()) return;
        if (input.required && !input.disabled && !input.value.trim()) return error("请填写必填项。");
    }
    if (step === ACCOUNT && byId("password").value !== byId("confirmPassword").value) return error("两次输入的密码不一致。");
    if (step === PROTOCOLS) {
        const ports = protocols.filter(enabled).map(port);
        if (!ports.length) return error("请至少开启一种入站协议。");
        if (new Set(ports).size !== ports.length) return error("已开启的协议端口不能重复。");
    }
    if (step === REALITY) {
        const target = value("target");
        if (!/^[^/:\s]+:443$/.test(target)) return error("目标地址应为 域名:443。");
        if (value("serverNames").split(",")[0].trim().toLowerCase() !== target.slice(0, -4).toLowerCase())
            return error("Server Names 第一项应与目标域名一致。");
    }
    if (step === REVIEW) {
        next.textContent = "正在保存…";
        if (await finish()) location.replace("/?welcome=1");
        else if (step === REVIEW) next.textContent = "完成初始化";
        return;
    }
    show(step === PROTOCOLS && !enabled("vless") ? REVIEW : step + 1);
};

// 清除旧版设置链接中的片段，不读取或提交其内容。
function clearLegacyFragment() {
    if (location.hash) history.replaceState(null, "", location.pathname + location.search);
}
clearLegacyFragment();
window.addEventListener("hashchange", clearLegacyFragment);
show(ACCOUNT);
