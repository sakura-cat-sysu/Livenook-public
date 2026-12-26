import Cocoa

extension Companion {
    @objc func stopNow() {
        closeLoginSheet(onlyRoomBound: true)
        hideToast()
        danmakuPopover.close()
        danmaku.clear()
        danmaku.setPaused(false)
        danmaku.setReplayHidden(false)
        danmakuFilter.reset()
        session = UUID()
        mediaID = UUID()
        recovery = PlaybackRecovery()
        mediaPath = nil
        ticker?.invalidate()
        ticker = nil
        decoder.stop()
        activeMedia = false
        awaitingFrame = false
        lastDecoded = nil
        paused = false
        authorName = ""
        roomHeading = AppIdentity.name
        syncHeading()
        welcome.isHidden = false
        decoder.view.isHidden = true
        setPauseEnabled(false)
        syncButtons()
        try? inputWriter?.close()
        inputWriter = nil
        resetControls()
        if let runner, runner.isRunning { runner.terminate() }
        runner = nil
        url = nil
        updateStar()
        rowLengths.removeAll()
        unread = 0
        chatFollowsBottom = true
        chatReadingY = nil
        setLatestVisible(false)
        chat.string = ""
        messageCount = 0
        placeholder.stringValue = "等待连接"
        hint.stringValue = "连接后在这里查看实时聊天。"
        chatNotice("")
        blank.isHidden = false
        scroll.isHidden = true
        retryChat.isEnabled = false
        external.isEnabled = false
        notice(StageArt.prompt)
        syncLiveDot()
    }
    func playRoom(_ link: RoomLink) {
        let input = link.address
        sitePicker.selectItem(at: link.site)
        entry.stringValue = link.display
        siteChanged()
        window.makeFirstResponder(nil)
        if (currentInput == input || url?.absoluteString == input) && link.site == currentSite
            && runner?.isRunning == true && (pending || reloadButton.isEnabled)
        {
            reloadRoom()
            return
        }
        guard PythonBridge.available("bridge.py") else {
            notice(PythonBridge.unavailable, error: true)
            return
        }
        stopNow()
        let dir = fm.temporaryDirectory.appendingPathComponent("live-" + UUID().uuidString, isDirectory: true)
        do {
            try fm.createDirectory(
                at: dir, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        } catch {
            notice("无法创建临时播放目录。", error: true)
            return
        }
        mediaPath = dir
        let pipe = Pipe()
        let inputPipe = Pipe()
        let siteCode = RoomLink.platforms[link.site].code
        let storedAuth = AccountStore.supportedSites.contains(siteCode) ? accounts.load(siteCode) : nil
        var bridgeArgs = [siteCode, dir.path]
        if storedAuth != nil { bridgeArgs.append("--auth-stdin") }
        let process = PythonBridge.process("bridge.py", arguments: bridgeArgs, input: inputPipe, output: pipe)
        process.terminationHandler = { _ in try? FileManager.default.removeItem(at: dir) }
        let current = session
        do {
            try process.run()
            runner = process
            let writeLine: (String) throws -> Void = { raw in
                let clean = raw.replacingOccurrences(of: "\n", with: " ").replacingOccurrences(of: "\r", with: " ")
                try inputPipe.fileHandleForWriting.write(contentsOf: Data((clean + "\n").utf8))
            }
            try writeLine(input)
            if let auth = storedAuth { try writeLine(auth) }
            inputWriter = inputPipe.fileHandleForWriting
            currentInput = input
            currentSite = link.site
        } catch {
            if runner == nil { try? fm.removeItem(at: dir) }
            stopNow()
            notice("无法启动本地解析程序。", error: true)
            return
        }
        notice("正在识别直播间…")
        roomHeading = "正在连接"
        syncHeading()
        ticker = Timer.scheduledTimer(withTimeInterval: 0.6, repeats: true) { [weak self] _ in self?.pollDecoder() }
        placeholder.stringValue = "正在连接直播间"
        hint.stringValue = "聊天加载后会在这里显示"
        let inbox = roomInbox()
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            PythonBridge.readLines([String: String].self, from: pipe, handle: inbox.submit)
            DispatchQueue.main.async { [weak self] in
                guard let self, self.session == current else { return }
                self.stopNow()
                self.notice("本地解析已退出，请重试或重新解压 Livenook。", error: true)
            }
        }
    }

    func roomInbox(dispatch: @escaping RoomEventInbox.Dispatch = RoomEventInbox.onMain) -> RoomEventInbox {
        let current = session
        return RoomEventInbox(dispatch: dispatch) { [weak self] events in
            self?.receiveBatch(events, from: current)
        }
    }

    @discardableResult
    func command(_ op: String, _ value: String = "") -> Bool {
        guard let inputWriter, runner?.isRunning == true else { return false }
        do {
            var data = try JSONEncoder().encode(["op": op, "value": value])
            data.append(10)
            try inputWriter.write(contentsOf: data)
            return true
        } catch {
            if op != "chat" && op != "auth" { notice("连接已断开，请重新播放。", error: true) }
            return false
        }
    }
    @objc func reloadRoom() {
        guard reloadButton.isEnabled, !pending else { return }
        let couldSelect = quality.isEnabled
        pending = true
        setReloadEnabled(false)
        quality.isEnabled = false
        if retryChat.isEnabled { chatNotice("正在刷新聊天…") }
        if !command("refresh") {
            pending = false
            setReloadEnabled(true)
            quality.isEnabled = couldSelect
            if retryChat.isEnabled { handleChatStatus("聊天刷新失败") }
        }
    }
    @objc func pickQuality() {
        guard let selectedQualityKey, !pending else { return }
        command("quality", selectedQualityKey)
    }

    func receive(_ obj: [String: String]) {
        receiveBatch([obj], from: session)
    }

    private func receiveBatch(_ events: [RoomEventInbox.Event], from current: UUID) {
        var messages = [[String]]()
        for event in events {
            guard session == current else { return }
            // Show older messages before the next connection status, never after it.
            if event["kind"] != "msg", !messages.isEmpty {
                appendBatch(messages)
                messages.removeAll(keepingCapacity: true)
            }
            receive(event, messages: &messages)
        }
        if !messages.isEmpty { appendBatch(messages) }
    }

    private func receive(_ obj: [String: String], messages: inout [[String]]) {
        let text = obj["text"] ?? ""
        switch obj["kind"] {
        case "media":
            if inputLink?.address == currentInput { showLinkError("") }
            receiveMedia(obj)
        case "info":
            let author = StatusChecks.author(obj["name"] ?? "")
            let topic = (obj["title"] ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            guard !author.isEmpty || !topic.isEmpty else { return }
            if !author.isEmpty { authorName = author }
            let parts = [authorName, topic == authorName ? "" : topic]
            roomHeading = parts.filter { !$0.isEmpty }.joined(separator: "  ·  ")
            syncHeading()
            refreshFavoriteEditor?()
        case "raw":
            directPlayback = true
            followingLive = true
            ended = false
            statusTime = 0
            live.isEnabled = false
            scale.isEnabled = false
            history.stringValue = "该格式不支持回看"
            position.stringValue = "直播中"
            position.textColor = AppPalette.accent
            syncLiveDot()
        case "time": timeline(obj)
        case "quality": updateQuality(obj)
        case "auth": handleAuthEvent(obj)
        case "status":
            if text != "已连接" { notice(text) }
        case "error":
            notice(text, error: true)
            if !activeMedia && !awaitingFrame && inputLink?.address == currentInput {
                showLinkError(text)
            }
            #if QA
                print("ERROR", text)
            #endif
        case "invalid":
            let stillSelected =
                inputLink?.address == currentInput || (currentInput == Self.ksHome && selectedSite == 4)
            stopNow()
            notice(text, error: true)
            if stillSelected { showLinkError(text) }
        case "chooseKS": showKuaishouRooms(obj["options"] ?? "")
        case "room":
            let site = currentSite
            guard RoomLink.platforms.indices.contains(site), obj["site"] == RoomLink.platforms[site].code else {
                return
            }
            roomHeading = platformName + "直播"
            syncHeading()
            defer {
                updateStar()
                refreshFavoriteEditor?()
            }
            if let link = obj["url"], link.hasPrefix(RoomLink.platforms[site].base), let parsed = URL(string: link)
            {
                url = parsed
                external.isEnabled = true
            }
            if url != nil || site == 0 {
                retryChat.isEnabled = true
                placeholder.stringValue = "等待聊天消息"
                hint.stringValue = "聊天内容会自动滚动。"
                chatNotice("正在连接聊天…")
            } else {
                placeholder.stringValue = "此分享链接缺少网页房间号"
                hint.stringValue = "请使用电脑端直播间网址。"
            }
        case "chatStatus":
            handleChatStatus(text)
        case "chatError":
            noChat("聊天连接已断开")
        case "msg":
            messages.append([obj["name"] ?? "观众", text])
        default: break
        }
    }

}
