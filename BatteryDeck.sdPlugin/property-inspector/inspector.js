(() => {
  // Stream Deckに保存するアクション設定と通信状態をまとめて管理する。
  const settings = {
    device: "inzone",
    part: "left",
    command: "",
    icon100: "",
    icon80: "",
    icon60: "",
    icon40: "",
    icon20: "",
  };
  let context = "";
  let actionUuid = "";
  let pluginUuid = "";
  let socket;
  let pendingSave = false;
  let saveTimer;
  const pendingIconImports = new Map();

  // Stream Deckからの接続時に設定を復元し、プラグインとのWebSocket通信を開始する。
  window.connectElgatoStreamDeckSocket = (port, uuid, registerEvent, info, actionInfo) => {
    const action = typeof actionInfo === "string" ? JSON.parse(actionInfo) : actionInfo || {};
    context = action.context;
    actionUuid = typeof action.action === "string"
      ? action.action
      : "com.teccu.batterydeck.inzone-battery";
    pluginUuid = uuid;
    if (action.payload && action.payload.settings) {
      Object.assign(settings, action.payload.settings);
    }
    delete settings.profile;
    renderSettings();
    socket = new WebSocket(`ws://127.0.0.1:${port}`);
    socket.addEventListener("open", () => {
      socket.send(JSON.stringify({ event: registerEvent, uuid }));
      flushSave();
    });
    socket.addEventListener("message", handleIconImportResponse);
  };

  // 保存済みのデバイス・表示部位・コマンド・アイコンを設定画面へ反映する。
  function renderSettings() {
    document.querySelector("#device").value = settings.device;
    document.querySelector("#part").value = settings.part;
    document.querySelector("#part-section").hidden = settings.device !== "inzone";
    document.querySelector("#command").value = settings.command;
    document.querySelectorAll(".icon-option").forEach(row => {
      const key = row.dataset.setting;
      const image = row.querySelector("img");
      if (settings[key]) image.src = settings[key];
      else image.removeAttribute("src");
    });
  }

  // デバイス変更時はINZONE Buds専用の表示部位設定を出し分ける。
  document.querySelector("#device").addEventListener("change", event => {
    updateSetting("device", event.target.value);
    document.querySelector("#part-section").hidden = settings.device !== "inzone";
  });

  // 入力変更をまとめて保存し、連続入力中の通信回数を抑える。
  function save() {
    pendingSave = true;
    if (!socket || socket.readyState !== WebSocket.OPEN) return;
    clearTimeout(saveTimer);
    saveTimer = setTimeout(flushSave, 150);
  }

  // 保留中の設定をStream Deckへ送信して永続化する。
  function flushSave() {
    if (!pendingSave || !socket || socket.readyState !== WebSocket.OPEN) return;
    if (!context || !actionUuid || !pluginUuid) {
      console.error("設定を保存できません: Stream Deckのアクション情報がありません。");
      return;
    }
    clearTimeout(saveTimer);
    pendingSave = false;
    socket.send(JSON.stringify({
      event: "setSettings",
      action: actionUuid,
      context: pluginUuid,
      targetContext: context,
      payload: { ...settings }
    }));
  }

  // 設定値を更新し、変更内容の保存を予約する。
  function updateSetting(key, value) {
    settings[key] = value;
    save();
  }

  // 表示部位とキー押下コマンドの変更を保存対象へ反映する。
  document.querySelector("#part").addEventListener("change", event => {
    updateSetting("part", event.target.value);
  });

  document.querySelector("#command").addEventListener("input", event => {
    updateSetting("command", event.target.value);
  });

  // 各残量帯のボタンから画像選択を依頼し、返されたPNGをプレビュー・保存する。
  document.querySelectorAll(".icon-option").forEach(row => {
    const key = row.dataset.setting;
    const preview = row.querySelector("img");
    const picker = row.querySelector("button");
    picker.addEventListener("click", async () => {
      picker.disabled = true;
      try {
        const imageData = await requestIconFromPlugin();
        if (!imageData) return;
        preview.src = imageData;
        updateSetting(key, imageData);
      } catch (error) {
        console.error("画像を読み込めませんでした", error);
        alert(`画像を読み込めませんでした。\n${error.message}`);
      } finally {
        picker.disabled = false;
      }
    });
  });

  // プラグインから返された画像・キャンセル・エラーを対応する要求へ振り分ける。
  function handleIconImportResponse(event) {
    const message = JSON.parse(event.data);
    if (message.event !== "sendToPropertyInspector" ||
        message.action !== actionUuid ||
        message.context !== context) {
      return;
    }

    const payload = message.payload || {};
    const pending = pendingIconImports.get(payload.requestId);
    if (!pending) return;
    clearTimeout(pending.timeout);
    pendingIconImports.delete(payload.requestId);
    if (typeof payload.error === "string") {
      pending.reject(new Error(payload.error));
    } else if (payload.canceled === true) {
      pending.resolve(null);
    } else if (typeof payload.image === "string") {
      pending.resolve(payload.image);
    } else {
      pending.reject(new Error("画像変換結果を受信できませんでした。"));
    }
  }

  // ネイティブ画像選択とPNG変換をプラグインへ依頼し、応答をPromiseで待つ。
  function requestIconFromPlugin() {
    if (!socket || socket.readyState !== WebSocket.OPEN) {
      return Promise.reject(new Error("Stream Deckとの接続がありません。"));
    }
    if (!context || !actionUuid || !pluginUuid) {
      return Promise.reject(new Error("Stream Deckのアクション情報がありません。"));
    }

    const requestId = `${Date.now()}-${Math.random().toString(36).slice(2)}`;
    return new Promise((resolve, reject) => {
      const timeout = setTimeout(() => {
        pendingIconImports.delete(requestId);
        reject(new Error("画像の変換応答がありませんでした。"));
      }, 120000);
      pendingIconImports.set(requestId, { resolve, reject, timeout });
      try {
        socket.send(JSON.stringify({
          event: "sendToPlugin",
          action: actionUuid,
          context: pluginUuid,
          targetContext: context,
          payload: { iconPicker: { requestId } }
        }));
      } catch (error) {
        clearTimeout(timeout);
        pendingIconImports.delete(requestId);
        reject(error);
      }
    });
  }

  // 画面を離れる直前や非表示になった時にも設定を保存する。
  window.addEventListener("pagehide", flushSave);
  document.addEventListener("visibilitychange", () => {
    if (document.visibilityState === "hidden") flushSave();
  });

})();
