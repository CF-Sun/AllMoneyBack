// 網站對話記帳框（照搬現行 ChatWidget）
(function () {
  "use strict";
  const { api, esc } = window.AMB;
  const toggles = document.querySelectorAll("[data-chat-toggle]");
  const fab = document.getElementById("chat-toggle");
  const scrim = document.getElementById("chat-scrim");
  const panel = document.getElementById("chat-panel");
  const list = document.getElementById("chat-list");
  const form = document.getElementById("chat-form");
  const input = document.getElementById("chat-input");
  const send = document.getElementById("chat-send");
  if (!toggles.length || !panel) return;

  const WELCOME = "嗨！我是記帳助理\n直接告訴我就能記帳，例如：\n「今天午餐現金120」\n「7/10 轉帳繳電費 856」\n也可以問「這個月花多少？」";
  const messages = [{ role: "assistant", text: WELCOME }];
  let sending = false;
  let composing = false;

  function render() {
    list.innerHTML = messages
      .map(
        (m) => `<div class="flex ${m.role === "user" ? "justify-end" : "justify-start"}">
          <div class="max-w-[85%] whitespace-pre-wrap rounded-2xl px-3.5 py-2 text-[15px] leading-relaxed md:text-sm ${
            m.role === "user" ? "rounded-br-sm bg-green-600 text-white" : "rounded-bl-sm bg-gray-100 text-gray-800"
          }">${esc(m.text)}</div></div>`
      )
      .join("") +
      (sending ? '<div class="flex justify-start"><div class="rounded-2xl rounded-bl-sm bg-gray-100 px-3 py-2 text-sm text-gray-400">思考中…</div></div>' : "");
    list.scrollTop = list.scrollHeight;
    send.disabled = sending;
  }

  function setOpen(open) {
    panel.classList.toggle("hidden", !open);
    panel.classList.toggle("flex", open);
    scrim?.classList.toggle("hidden", !open);
    fab?.querySelector(".chat-icon-open")?.classList.toggle("hidden", open);
    fab?.querySelector(".chat-icon-close")?.classList.toggle("hidden", !open);
    toggles.forEach((t) => t.setAttribute("aria-expanded", String(open)));
    // 手機全螢幕面板開啟時，背景不跟著捲動
    document.body.classList.toggle("max-md:overflow-hidden", open);
    if (open) {
      render();
      if (window.matchMedia("(min-width: 48rem)").matches) input.focus();
    }
  }
  const isOpen = () => !panel.classList.contains("hidden");

  toggles.forEach((t) => t.addEventListener("click", () => setOpen(!isOpen())));
  panel.querySelector("[data-chat-close]")?.addEventListener("click", () => setOpen(false));
  scrim?.addEventListener("click", () => setOpen(false));
  document.addEventListener("keydown", (e) => e.key === "Escape" && isOpen() && setOpen(false));

  input.addEventListener("compositionstart", () => (composing = true));
  input.addEventListener("compositionend", () => (composing = false));

  form.addEventListener("submit", async (e) => {
    e.preventDefault();
    const text = input.value.trim();
    if (!text || sending || composing) return;
    input.value = "";
    messages.push({ role: "user", text });
    sending = true;
    render();
    try {
      const data = await api("POST", "/api/chat", { message: text });
      messages.push({ role: "assistant", text: data.reply });
      window.dispatchEvent(new CustomEvent("amb:chat-done"));
    } catch (err) {
      messages.push({ role: "assistant", text: err.message || "連線失敗，請稍後再試" });
    } finally {
      sending = false;
      render();
      input.focus();
    }
  });
})();
