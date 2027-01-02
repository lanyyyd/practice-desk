const $ = (id) => document.getElementById(id),
  esc = (s) =>
    String(s ?? "").replace(/[&<>"']/g, (c) => "&#" + c.charCodeAt(0) + ";");
let token = "",
  state = {},
  page = "",
  admin = false,
  serial = 0;
const say = (t) => ($("notice").textContent = t);
async function api(path, body) {
  const r = await fetch("/api/" + path, {
    method: body ? "POST" : "GET",
    headers: {
      "Content-Type": "application/json",
      Authorization: "Bearer " + token,
    },
    body: body ? JSON.stringify(body) : undefined,
  });
  const data = await r.json();
  if (!r.ok) {
    if (r.status === 401 && token) reset();
    throw Error(data.detail || "请求失败");
  }
  return data;
}
function reset() {
  serial++;
  token = "";
  state = {};
  $("page").innerHTML = $("nav").innerHTML = "";
  $("logout").hidden = $("page").hidden = true;
  $("login").hidden = false;
  $("pass").value = "";
  say("");
}
function run(fn) {
  return async (e) => {
    e?.preventDefault();
    say("");
    try {
      await fn(e);
    } catch (x) {
      say(x.message);
    }
  };
}
$("logout").onclick = run(async () => {
  try {
    await api("logout", {});
  } finally {
    reset();
  }
});
$("sign").onsubmit = run(async () => {
  const d = await api("login", {
    name: $("uname").value.trim(),
    password: $("pass").value,
  });
  token = d.token;
  admin = d.admin;
  $("pass").value = "";
  $("login").hidden = true;
  $("page").hidden = $("logout").hidden = false;
  const menu = admin ? ["概览", "账号", "题库", "Agent 导入", "模型", "练习"] : ["练习"];
  $("nav").innerHTML = menu.map((t) => "<button>" + t + "</button>").join("");
  for (const el of $("nav").children)
    el.onclick = run(() => load(el.textContent));
  await load(menu[0]);
});
function table(headers, lines) {
  return (
    '<div class="scroll"><table><tr>' +
    headers.map((x) => "<th>" + x + "</th>").join("") +
    "</tr>" +
    lines
      .map(
        (line) =>
          "<tr>" + line.map((t) => "<td>" + t + "</td>").join("") + "</tr>",
      )
      .join("") +
    "</table></div>"
  );
}
const opts = (list) =>
  list
    .map((b) => '<option value="' + b.id + '">' + esc(b.name) + "</option>")
    .join("");
const check = (id, text, v) =>
  '<label><input type="checkbox" id="' +
  id +
  '" ' +
  (v ? "checked" : "") +
  "> " +
  text +
  "</label>";
async function load(name) {
  let s = ++serial;
  page = name;
  for (const el of $("nav").children)
    el.classList.toggle("active", el.textContent === name);
  const d = admin ? await api("admin") : { banks: await api("banks") };
  if (s !== serial) return;
  state = d;
  $("page").innerHTML = "<h1>" + name + '</h1><div id="body"></div>';
  ({ 概览: overview, 账号: users, 题库: banks, "Agent 导入": agent, 模型: config, 练习: practice })[
    name
  ]();
}
function overview() {
  let stats = Object.fromEntries(state.stats.map((x) => [x.action, x.n])),
    total = (stats["题库"] || 0) + (stats["合并"] || 0) + (stats.AI || 0);
  let statsCards = {
    成功查询: total,
    题库命中率: total
      ? Math.round((100 * (stats["题库"] || 0)) / total) + "%"
      : "—",
    识图请求: stats["识图"],
    "OCR 转识图": stats["OCR 转识图"],
    "AI 解题": (stats["解题"] || 0) + (stats["候选核对"] || 0) + (stats["简答缩写"] || 0) + (stats["简答重答"] || 0),
    合并请求: stats["合并"],
    失败请求: stats["失败"],
  };
  $("body").innerHTML =
    "<p>过去 24 小时 · " +
    (state.configured ? "已配置模型" : "尚未配置模型，可先试用示例题库") +
    '</p><div class="grid">' +
    Object.entries(statsCards)
      .map(
        ([k, v]) =>
          '<div class="panel"><small>' +
          k +
          "</small><b>" +
          (v || 0) +
          "</b></div>",
      )
      .join("") +
    '</div><article><div class="row"><h2>近期活动</h2><button id="refresh">刷新</button></div>' +
    table(
      ["时间", "账号", "科目", "操作", "耗时"],
      state.events.map((x) => [
        new Date(x.ts * 1000).toLocaleString(),
        esc(x.name),
        esc(state.banks.find((b) => b.id === x.bank)?.name || "—"),
        esc(x.action),
        x.ms ? x.ms + " ms" : "—",
      ]),
    ) +
    "</article>";
  $("refresh").onclick = run(() => load(page));
}
function users() {
  $("body").innerHTML =
    '<div class="split"><article><h2 id="heading">注册账号</h2><form id="edit"><label>账号<input id="name" required></label><label>密码<input id="pwd" type="password" required minlength="7" maxlength="160" placeholder="至少 7 位，可使用纯数字" autocomplete="new-password"></label><p>所有成员都能使用全部已启用题库。</p>' +
    check("enable", "允许登录", true) +
    '<div class="row"><button class="primary">保存</button><button type="button" id="cancel">重置表单</button></div></form></article><div class="panel"><h2>成员 · ' +
    state.users.length +
    "</h2>" +
    table(
      ["账号", "状态", ""],
      state.users.map((u, i) => [
        esc(u.name),
        u.enabled ? "正常" : "停用",
        '<button id="u' + i + '">编辑</button>',
      ]),
    ) +
    "</div></div>";
  state.users.forEach(
    (u, i) =>
      ($("u" + i).onclick = () => {
        $("heading").textContent = "编辑账号";
        $("name").value = u.name;
        $("name").disabled = true;
        $("pwd").value = "";
        $("enable").checked = u.enabled;
        $("pwd").required = false;
        $("pwd").placeholder = "留空保留原密码，修改时至少 7 位";
      }),
  );
  $("cancel").onclick = users;
  $("edit").onsubmit = run(async () => {
    await api("users", {
      name: $("name").value,
      new: !$("name").disabled,
      password: $("pwd").value,
      enabled: $("enable").checked,
    });
    await load(page);
    say("账号已保存");
  });
}
async function reviewBanks() {
  const button = $("reviewBanks");
  const panel = $("reviewPanel");
  button.disabled = true;
  try {
    const { total, groups } = await api("admin/bank-review");
    if (!panel.isConnected) return;
    const sources = new Map(state.banks.map((b) => [b.id, b.name]));
    const kinds = {
      single: "单选",
      multi: "多选",
      blank: "填空",
      judge: "判断",
      short: "简答",
    };
    const labels = {
      conflict: "答案冲突",
      options: "需核对选项",
      type: "题型或空数不同",
      references: "简答多版本",
    };
    const list = groups.map(({ reason, stem, entries }) => {
      const rows = entries.map((item) => [
        "<b>#" + item.id + "</b> · " + esc(sources.get(item.bank)) +
          "<br><small>" + kinds[item.type] + "</small>" +
          (item.conflict ? ' <span class="conflict">答案冲突</span>' : ""),
        item.options.length ? item.options.map(esc).join("<br>") : "—",
        item.answers.map(esc).join("、"),
      ]);
      return (
        '<details><summary><b class="' + (reason === "conflict" ? "conflict" : "") +
        '">' + labels[reason] + "</b> " + esc(stem) + "</summary>" +
        table(["记录 ID 与来源", "选项", "题库答案"], rows) + "</details>"
      );
    });
    panel.innerHTML =
      "<p>已检查全部启用题库中的 " + total + " 条记录，" +
      (groups.length ? "发现 " + groups.length + " 组同题差异。展开可对照原答案。" : "未发现同题差异。") +
      "</p>" + list.join("");
    button.textContent = "重新检查";
    $("hideReview").hidden = false;
  } finally {
    button.disabled = false;
  }
}
function banks() {
  $("body").innerHTML =
    '<article><div class="row"><h2>全题库模式</h2>' +
    check("allBanks", "开启全题库查题", state.all_banks) +
    "</div><p>开启后，即使成员只选了一科，也会搜索全部已启用题库。关闭后按客户端选择查找。</p>" +
    "<p>同一道简答题有多份参考答案时，优先显示所选科目的版本，否则显示最早入库的版本。全题库查询不会自动保存新题。</p>" +
    '<div class="row"><button id="reviewBanks">检查同题差异</button><button id="hideReview" hidden>收起结果</button><small>仅检查已启用题库，不会修改题目。</small></div>' +
    '<div id="reviewPanel" aria-live="polite"></div></article>' +
    '<article><form class="row" id="add"><input id="new" placeholder="输入科目名称" required><button class="primary">新建题库</button></form>' +
    state.banks
      .map(
        (b) =>
          '<div class="row"><input id="n' +
          b.id +
          '" value="' +
          esc(b.name) +
          '"><span>' +
          b.n +
          " 道</span>" +
          check("e" + b.id, "启用", b.enabled) +
          '<button id="s' +
          b.id +
          '">保存</button></div>',
      )
      .join("") +
    '</article><article><h2>题目检索</h2><form id="find" class="row"><select id="bank">' +
    opts(state.banks) +
    '</select><input id="search" placeholder="题干或选项"><button>查询</button></form><div id="list"></div><div class="row"><button id="back">上一页</button><button id="more">下一页</button></div></article>';
  $("add").onsubmit = run(async () => {
    await api("bank", { name: $("new").value });
    await load(page);
  });
  $("reviewBanks").onclick = run(reviewBanks);
  $("hideReview").onclick = () => {
    $("reviewPanel").replaceChildren();
    $("hideReview").hidden = true;
    $("reviewBanks").textContent = "检查同题差异";
  };
  $("allBanks").onchange = run(async (event) => {
    const box = event.target;
    const on = box.checked;
    box.disabled = true;
    try {
      const saved = await api("all-banks", { enabled: on });
      if (!box.isConnected) return;
      state.all_banks = box.checked = saved.all_banks;
      say(on ? "已开启全题库模式" : "已关闭全题库模式");
    } catch (e) {
      box.checked = !on;
      throw e;
    } finally {
      box.disabled = false;
    }
  });
  state.banks.forEach(
    (b) =>
      ($("s" + b.id).onclick = run(async () => {
        await api("bank", {
          id: b.id,
          name: $("n" + b.id).value,
          enabled: $("e" + b.id).checked,
        });
        await load(page);
        say("已保存");
      })),
  );
  let skip = 0,
    rev = 0;
  async function find() {
    const r = ++rev,
      seq = serial,
      items = await api(
        "questions?bank=" +
          $("bank").value +
          "&skip=" +
          skip +
          "&search=" +
          encodeURIComponent($("search").value),
      );
    if (r !== rev || seq !== serial) return;
    $("list").innerHTML = table(
      ["题目与选项", "答案", ""],
      items.map((x) => {
        const q = JSON.parse(x.question);
        return [
          "<small>#" + x.id + "</small> " + esc(q.stem) + "<br><small>" + esc(q.options.join(" / ")) + "</small>",
          esc(JSON.parse(x.result).answers.join("、")),
          '<button id="r' + x.id + '">下架</button>',
        ];
      }),
    );
    $("back").disabled = !skip;
    $("more").disabled = items.length < 50;
    items.forEach(
      (x) =>
        ($("r" + x.id).onclick = run(async () => {
          if (confirm("确认从题库移除此题？")) {
            await api("remove/" + x.id, {});
            await load(page);
          }
        })),
    );
  }
  $("back").onclick = run(() => {
    skip -= 50;
    return find();
  });
  $("more").onclick = run(() => {
    skip += 50;
    return find();
  });
  $("bank").onchange = $("find").onsubmit = run(() => {
    skip = 0;
    return find();
  });
  run(find)();
}
function agent() {
  const expires = state.agent_expires * 1000;
  const active = expires > Date.now();
  $("body").innerHTML = `
    <article><h2>逐题导入</h2>
      <p>让 Agent 读取你提供的文档或文字，选择已启用的科目并逐题上传。已有题目的答案不会被覆盖。</p>
      <div class="row"><a href="/static/AGENT.md" download="AGENT.md">下载 Agent 使用文档</a>
      <button id="copyGuide">复制文档</button></div>
      <label>服务器根地址<input readonly id="origin"></label>
      <p>请通过安全的密钥配置将下方密钥交给 Agent，无需提供管理密码或模型密钥。</p>
    </article>
    <article><h2>导入密钥</h2>
      <p id="keyStatus"></p><div class="row">
      <button id="issue" class="primary">${active ? "重新生成" : "生成密钥"}</button>
      <button id="revoke" ${active ? "" : "disabled"}>撤销密钥</button></div>
      <section id="once" hidden><label>仅显示一次，离开本页前请保存<input readonly id="secret" autocomplete="off"></label>
      <button id="copyKey">复制密钥</button></section>
      <p>有效期 30 天，仅可列出题库并新增题目。重新生成会使旧密钥立即失效。</p></article>
    <article><h2>可导入题库</h2>${table(["ID", "科目", "题数"],
      state.banks.filter(b => b.enabled).map(b => [b.id, esc(b.name), b.n]))}</article>`;
  $("origin").value = location.origin;
  $("keyStatus").textContent = active ? "有效至 " + new Date(expires).toLocaleString() : "暂无有效密钥";
  $("copyGuide").onclick = run(async () => {
    const response = await fetch("/static/AGENT.md");
    if (!response.ok) throw Error("读取文档失败");
    await navigator.clipboard.writeText(await response.text());
    say("已复制文档，另行提供服务器地址和密钥");
  });
  $("issue").onclick = run(async () => {
    if (active && !confirm("旧密钥将立即失效，确定重新生成？")) return;
    const current = serial;
    $("issue").disabled = true;
    let data;
    try { data = await api("admin/agent-key", {}); }
    catch (e) { if (current === serial) $("issue").disabled = false; throw e; }
    if (current !== serial) return;
    $("secret").value = data.token;
    $("once").hidden = false;
    $("revoke").disabled = false;
    $("keyStatus").textContent = "有效至 " + new Date(data.expires * 1000).toLocaleString();
  });
  $("copyKey").onclick = run(async () => {
    await navigator.clipboard.writeText($("secret").value);
    say("已复制导入密钥");
  });
  $("revoke").onclick = run(async () => {
    if (!confirm("立即撤销当前导入密钥？")) return;
    await api("admin/agent-key/revoke", {});
    await load(page);
    say("已撤销");
  });
}
function config() {
  let c = state.settings;
  let available = [
    ...new Set([...(c.models || []), c.model].filter(Boolean)),
  ];
  let selected = new Set(
    (c.models && c.models.length ? c.models : [c.model]).filter(Boolean),
  );
  const modelPicks = () =>
    available.length
      ? '<div class="models">' +
        available
          .map(
            (m) =>
              '<label><input type="checkbox" class="modelPick" value="' +
              esc(m) +
              '"' +
              (selected.has(m) ? " checked" : "") +
              "> " +
              esc(m) +
              "</label>",
          )
          .join("") +
        "</div>"
      : '<p class="dim">填写 Base URL 和 API Key 后点击「获取模型列表」，再勾选允许客户端切换的模型。</p>';
  $("body").innerHTML =
    '<article><h2>OpenAI 兼容接口</h2><p>Base URL 需包含版本路径，例如 https://api.openai.com/v1。模型配置仅保存在服务端，客户端只能切换下方勾选的模型。</p><form id="cfg">' +
    '<label>Base URL<input id="base" type="text" value="' +
    esc(c.base) +
    '" autocomplete="off"></label>' +
    '<label>API Key<input id="key" type="password" value="" placeholder="' +
    (state.configured ? "已保存，留空保留原密钥" : "填写 API Key") +
    '" autocomplete="off"></label>' +
    '<div class="row"><button type="button" id="fetchModels">获取模型列表</button><small id="fetchHint">使用上方地址和密钥读取 /models，不会自动保存</small></div>' +
    '<label>默认模型<input id="model" type="text" value="' +
    esc(c.model) +
    '" autocomplete="off"></label>' +
    '<div id="modelPicks">' +
    modelPicks() +
    '</div><small style="display:block;margin:-8px 0 14px">勾选的模型都会在客户端开放思考强度 low、high、max，默认使用 low。</small>' +
    '<div class="row">' +
    check("vision", "允许上传题区图片", c.vision) +
    check("json_mode", "使用 JSON Object 模式", c.json_mode) +
    '</div><label>超时秒数（5–90）<input id="timeout" type="text" value="' +
    esc(c.timeout) +
    '" autocomplete="off"></label><label>并发上限（1–8）<input id="parallel" type="text" value="' +
    esc(c.parallel) +
    '" autocomplete="off"></label><label>识图指令<textarea id="extract">' +
    esc(c.extract) +
    '</textarea></label><label>解题指令<textarea id="solve">' +
    esc(c.solve) +
    '</textarea></label><div class="row"><button class="primary">保存配置</button><button type="button" id="text">测试文字</button><button type="button" id="image">测试识图</button></div><small>测试使用已保存的配置，会调用真实模型。</small></form></article>';
  $("modelPicks").onchange = (e) => {
    if (!e.target.classList.contains("modelPick")) return;
    const m = e.target.value;
    if (e.target.checked) selected.add(m);
    else selected.delete(m);
  };
  $("fetchModels").onclick = run(async () => {
    $("fetchModels").disabled = true;
    try {
      const d = await api("admin/models", {
        base: $("base").value.trim(),
        key: $("key").value,
      });
      const list = d.models || [];
      for (const m of list) {
        if (!available.includes(m)) available.push(m);
        selected.add(m);
      }
      if (!$("model").value.trim() && list.length) $("model").value = list[0];
      $("modelPicks").innerHTML = modelPicks();
      say("已获取 " + list.length + " 个模型，请勾选允许客户端切换的模型并保存配置");
    } finally {
      $("fetchModels").disabled = false;
    }
  });
  $("cfg").onsubmit = run(async () => {
    const def = $("model").value.trim();
    const models = [...$("modelPicks").querySelectorAll(".modelPick:checked")]
      .map((x) => x.value);
    if (def && !models.includes(def)) models.unshift(def);
    await api("config", {
      base: $("base").value,
      key: $("key").value,
      model: def,
      models,
      vision: $("vision").checked,
      json_mode: $("json_mode").checked,
      timeout: $("timeout").value,
      parallel: $("parallel").value,
      extract: $("extract").value,
      solve: $("solve").value,
    });
    await load(page);
    say("模型配置已保存");
  });
  for (const k of ["text", "image"])
    $(k).onclick = run(async () =>
      say(
        (await api("test/" + (k === "image" ? "vision" : "text"), {})).message,
      ),
    );
}

function practice() {
  const enabled = state.banks.filter((b) => b.enabled !== 0);
  if (enabled.length > 1) enabled.unshift({ id: 0, name: "全题库 · 所有启用科目" });
  $("body").innerHTML =
    '<p><a href="/static/demo.html" target="_blank">打开模拟练习页 ↗</a></p><article><form id="try"><div class="row"><select id="bank">' +
    opts(enabled) +
    '</select><select id="kind"><option value="single">单选题</option><option value="stem">只查题干</option><option value="multi">多选题</option><option value="judge">判断题</option><option value="blank">填空题</option><option value="short">简答题</option></select></div><label>题干或片段<input id="stem" required value="中国的首都是哪里？"></label><label id="choices">选项，每行一个。仅查题干可留空<textarea id="options">上海\n广州\n北京\n深圳</textarea></label><button class="primary">查询答案</button></form><div id="answer" class="answer"></div></article>';
  $("kind").onchange = () => {
    $("choices").hidden = !["single", "multi"].includes($("kind").value);
  };
  // Do not submit the demo options with a newly pasted question.
  let demoOptions = true;
  $("options").oninput = () => { demoOptions = false; };
  $("stem").oninput = () => {
    if (demoOptions && $("stem").value !== $("stem").defaultValue) {
      $("options").value = "";
      demoOptions = false;
    }
  };
  $("try").oninput = () => {
    serial++;
    $("answer").textContent = "";
  };
  $("try").onsubmit = run(async () => {
    let seq = ++serial,
      options = $("choices").hidden
        ? []
        : $("options").value.split("\n").map((v) => v.trim()).filter(Boolean);
    $("answer").textContent = "";
    let d = await api("resolve", {
      bank: +$("bank").value,
      capture: ["stem", "single", "multi"].includes($("kind").value) && options.length < 4,
      question: { type: $("kind").value, stem: $("stem").value, options },
    });
    if (seq !== serial) return;
    const format = (values) =>
      values.map((v) => {
        const index = d.question.options.indexOf(v);
        return (index < 0 || d.text_only ? "" : String.fromCharCode(65 + index) + " ") + v;
      }).join("、");
    const lines = [];
    if (d.matched_bank && $("bank").value === "0") lines.push("命中科目 · " + d.matched_bank.name);
    if (d.options_from_bank) lines.push(d.question.stem, d.text_only
      ? "页面选项不完整，请按答案文字核对。" : "字母按题库顺序，请核对选项文字。");
    if (d.answers_match === false) {
      lines.push("题库答案：" + format(d.answers), d.explanation,
        "AI答案：" + format(d.ai_answers), d.ai_explanation);
    } else {
      lines.push(format(d.answers), d.explanation || d.ai_explanation,
        d.answers_match ? "题库与 AI 一致" : d.source);
    }
    $("answer").textContent = lines.filter(Boolean).join("\n");
  });
}
