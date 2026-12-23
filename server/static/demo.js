const $ = (id) => document.getElementById(id),
  types = {
    single: "单选题",
    multi: "多选题",
    judge: "判断题",
    blank: "填空题",
    short: "简答题",
  };
let items = [],
  i = 0,
  timer;
function render() {
  if (!items.length) return;
  let q = items[i];
  $("count").textContent = "第 " + (i + 1) + " 题 / 共 " + items.length + " 题";
  $("question").innerHTML =
    '<div class="tag">' +
    types[q.type] +
    "</div><h2>" +
    q.stem +
    "</h2>" +
    q.options
      .map(
        (v, k) =>
          '<label class="opt"><input name="choices" type="' +
          (q.type === "multi" ? "checkbox" : "radio") +
          '">' +
          String.fromCharCode(65 + k) +
          ". " +
          v +
          "</label>",
      )
      .join("") +
    (q.options.length ? "" : '<textarea placeholder="在这里作答"></textarea>');
}
function jump(n) {
  if (!items.length) return;
  i = (i + n + items.length) % items.length;
  $("question").textContent = "载入中…";
  clearTimeout(timer);
  timer = setTimeout(render, 220);
}
function shuffle(list) {
  for (let k = list.length - 1; k > 0; k--) {
    let j = Math.floor(Math.random() * (k + 1));
    [list[j], list[k]] = [list[k], list[j]];
  }
}
$("shuffle").onclick = () => {
  shuffle(items);
  items.forEach((q) => shuffle(q.options));
  render();
};
$("next").onclick = () => jump(1);
$("prev").onclick = () => jump(-1);
document.onkeydown = (e) => {
  if (
    e.target.tagName !== "TEXTAREA" &&
    e.key.startsWith("Arrow") &&
    ["Left", "Right"].includes(e.key.slice(5))
  )
    jump(e.key === "ArrowLeft" ? -1 : 1);
};
fetch("/api/demo")
  .then((r) => r.json())
  .then((x) => {
    items = x;
    render();
  });
