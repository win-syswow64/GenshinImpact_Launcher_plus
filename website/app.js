"use strict";
document.documentElement.classList.add("js");
const menuButton = document.querySelector(".menu-toggle");
const navigation = document.querySelector("#navigation");
menuButton?.addEventListener("click", () => {
  const open = menuButton.getAttribute("aria-expanded") !== "true";
  menuButton.setAttribute("aria-expanded", String(open));
  menuButton.setAttribute("aria-label", open ? "关闭导航" : "打开导航");
  navigation.classList.toggle("is-open", open);
});
navigation?.addEventListener("click", event => {
  if (event.target.closest("a")) {
    navigation.classList.remove("is-open");
    menuButton.setAttribute("aria-expanded", "false");
    menuButton.setAttribute("aria-label", "打开导航");
  }
});
const previews = {
  home: {src: "assets/home.png", title: "游戏概览", caption: "游戏导航、资源进度与启动入口，在同一处呈现。", width: 1280, height: 800},
  gacha: {src: "assets/gacha.png", title: "抽卡分析", caption: "查看卡池分析、管理历史记录，支持档案导入与导出。", width: 1100, height: 760},
  time: {src: "assets/time.png", title: "时长日历", caption: "按周、月、年回看时长，让游玩记录更直观。", width: 1100, height: 760}
};
const tabs = [...document.querySelectorAll("[data-preview]")];
const previewImage = document.querySelector("#preview-image");
let selectedPreview = "home";
function selectPreview(tab, focus = false) {
  const item = previews[tab.dataset.preview];
  selectedPreview = tab.dataset.preview;
  tabs.forEach(button => {
    const selected = button === tab;
    button.setAttribute("aria-selected", String(selected));
    button.tabIndex = selected ? 0 : -1;
  });
  previewImage.src = item.src;
  previewImage.alt = `${item.title}示例界面`;
  previewImage.width = item.width;
  previewImage.height = item.height;
  document.querySelector("#preview-panel").setAttribute("aria-labelledby", tab.id);
  document.querySelector("#preview-caption").textContent = item.caption;
  if (focus) tab.focus();
}
tabs.forEach((tab, index) => {
  tab.addEventListener("click", () => selectPreview(tab));
  tab.addEventListener("keydown", event => {
    let next;
    if (event.key === "ArrowRight") next = (index + 1) % tabs.length;
    if (event.key === "ArrowLeft") next = (index + tabs.length - 1) % tabs.length;
    if (event.key === "Home") next = 0;
    if (event.key === "End") next = tabs.length - 1;
    if (next !== undefined) { event.preventDefault(); selectPreview(tabs[next], true); }
  });
});
const dialog = document.querySelector("#image-dialog");
document.querySelector(".zoom-button")?.addEventListener("click", () => {
  const item = previews[selectedPreview];
  const image = document.querySelector("#dialog-image");
  image.src = item.src;
  image.alt = `${item.title}放大预览，示例数据`;
  image.width = item.width;
  image.height = item.height;
  document.querySelector("#dialog-title").textContent = item.title;
  dialog.showModal();
  document.body.classList.add("dialog-open");
});
document.querySelector("#close-dialog")?.addEventListener("click", () => dialog.close());
dialog?.addEventListener("click", event => {
  if (event.target !== dialog) return;
  const bounds = dialog.getBoundingClientRect();
  if (event.clientX < bounds.left || event.clientX > bounds.right || event.clientY < bounds.top || event.clientY > bounds.bottom) dialog.close();
});
dialog?.addEventListener("close", () => document.body.classList.remove("dialog-open"));
document.querySelector("#copy-clone")?.addEventListener("click", async () => {
  const command = "git clone https://github.com/win-syswow64/GenshinImpact_Launcher_plus.git";
  const status = document.querySelector("#copy-status");
  try {
    await navigator.clipboard.writeText(command);
    status.textContent = "克隆命令已复制";
  } catch {
    status.textContent = "浏览器不允许复制，请从 GitHub Code 菜单获取克隆地址。";
  }
});
document.querySelectorAll(".heatmap").forEach(grid => {
  for (let i = 0; i < 36; i++) grid.appendChild(document.createElement("span"));
});
