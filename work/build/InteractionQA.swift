import Cocoa
import Security

extension Companion {
    func checkInteractions() throws {
        let originalSite = selectedSite
        let originalEntry = entry.stringValue
        defer {
            stopNow()
            sitePicker.selectItem(at: originalSite)
            entry.stringValue = originalEntry
            siteChanged()
        }
        try checkFavoriteFile()
        checkRuntime()
        try checkFavoriteIdentity()
        try checkAccounts()
        checkInbox()
        let screen = NSRect(x: 0, y: 25, width: 1440, height: 850)
        let normal = NSRect(x: 100, y: 80, width: 1050, height: 600)
        precondition(Self.visibleNormalFrame(normal, screens: [screen]) == normal)
        let lost = normal.offsetBy(dx: 2000, dy: 1000)
        precondition(screen.contains(Self.visibleNormalFrame(lost, screens: [screen])))
        decodedSize = (1920, 1080)
        syncQualityTooltip()
        precondition(heading.toolTip?.contains("1920×1080") == true)
        precondition(quality.toolTip?.contains("1920×1080") == true)
    }

    private func checkRuntime() {
        let root = Bundle.main.bundleURL.appendingPathComponent("Contents/Resources")
        precondition(PythonBridge.executable.path == root.appendingPathComponent("python/bin/python3.14").path)
        precondition(!PythonBridge.available("missing-script.py"))
        for script in ["bridge.py", "live_status.py", "auth_live.py"] {
            precondition(PythonBridge.available(script))
            let worker = PythonBridge.process(script, input: Pipe(), output: Pipe())
            precondition(worker.executableURL == PythonBridge.executable)
            precondition(worker.currentDirectoryURL?.path == root.path)
            precondition(worker.arguments == ["-I", "-B", "-S", "-u", root.appendingPathComponent(script).path])
            let env = worker.environment ?? [:]
            precondition(env["SSL_CERT_FILE"] == root.appendingPathComponent("vendor/certifi/cacert.pem").path)
            precondition(env["PYTHONPATH"] == nil && env["__PYVENV_LAUNCHER__"] == nil)
        }
        print("App-relative interpreter, worker isolation and bundled certificates passed")
    }

    private func checkFavoriteFile() throws {
        let file = fm.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? fm.removeItem(at: file) }
        let valid = #"{"name":"保留","address":"https://www.huya.com/100"}"#
        for bad in [
            "null", #"{"name":"缺少地址"}"#, #"{"address":"https://www.huya.com/200"}"#,
            #"{"name":null,"address":"https://www.huya.com/200"}"#, #"{"name":"无效","address":"invalid"}"#,
            #"{"name":"嵌套","address":"https://example.invalid/?url=https://www.huya.com/200"}"#,
        ] {
            let original = Data("[\(valid),\(bad)]".utf8)
            try original.write(to: file)
            let copy = RoomLibrary(file: file)
            precondition(copy.loadError != nil && copy.rooms.isEmpty)
            do {
                try copy.update(.direct(site: 1, code: "300"), name: "测试")
                preconditionFailure("Damaged favorites must never be overwritten")
            } catch {}
            let after = try Data(contentsOf: file)
            precondition(after == original)
        }
        let old = "https://v.douyin.com/Example"
        try Data(#"[{"name":"旧名称","address":"\#(old)"}]"#.utf8).write(to: file)
        let copy = RoomLibrary(file: file)
        try copy.update(RoomLink.parse(old)!, name: "改名")
        let json = try JSONDecoder().decode([[String: String]].self, from: Data(contentsOf: file))
        precondition(json == [["name": "改名", "address": old]])
    }

    private func checkFavoriteIdentity() throws {
        let saved = library.rooms[0].link
        let old = Process()
        let fresh = Process()
        checks.begin(old, addresses: [saved.address])
        checks.accept([saved.address, "live", "  示例主播  "], from: old)
        precondition(favoriteAuthor(saved) == "示例主播")
        checks.begin(fresh, addresses: [saved.address])
        checks.accept([saved.address, "offline", "过期"], from: old)
        checks.finish(old)
        checks.accept(["other", "live", "忽略"], from: fresh)
        checks.accept([saved.address, "unknown", "  "], from: fresh)
        checks.accept([saved.address, "replay"], from: fresh)
        precondition(checks.busy && checks.progress == 1 && checks.states[saved.address] == .replay)
        checks.finish(fresh)
        precondition(favoriteAuthor(saved) == "示例主播")
        checks.refresh([])
        precondition(favoriteAuthor(saved).isEmpty)

        for raw in ["https://v.douyin.com/Test/", "https://b23.tv/Test", "https://v.kuaishou.com/Test/"] {
            let shared = RoomLink.parse(raw)!
            let resolved = RoomLink.direct(site: shared.site, code: "60006")
            currentSite = shared.site
            currentInput = shared.address
            entry.stringValue = shared.display
            sitePicker.selectItem(at: shared.site)
            precondition(inputLink == shared)
            receive(["kind": "room", "site": currentSiteCode, "url": resolved.address])
            receive(["kind": "info", "name": "当前主播"])
            receive(["kind": "info", "name": "  ", "title": "新标题"])
            precondition(inputLink == resolved && favoriteAuthor(shared) == "当前主播")
            precondition(favoriteAuthor(resolved) == "当前主播" && favoriteAuthor(saved).isEmpty)
            try library.update(shared, name: "旧短链")
            precondition(inputLink == shared)
            try library.update(shared, name: nil)
            precondition(inputLink == resolved)
            stopNow()
        }
        print("Favorite file protection, short links, author cache and stale status checks passed")
    }

    private func checkAccounts() throws {
        // Keep a local process alive, but capture commands in a separate, unread pipe.
        let worker = Process()
        let lifetime = Pipe()
        let commands = Pipe()
        worker.executableURL = URL(fileURLWithPath: "/bin/cat")
        worker.standardInput = lifetime
        worker.standardOutput = FileHandle.nullDevice
        try worker.run()
        runner = worker
        inputWriter = commands.fileHandleForWriting
        let reader = commands.fileHandleForReading
        let originalUpdate = accounts.updateItem
        let originalAdd = accounts.addItem
        let originalDelete = accounts.deleteItem
        defer {
            inputWriter = nil
            runner = nil
            try? lifetime.fileHandleForWriting.close()
            worker.waitUntilExit()
            accounts.updateItem = originalUpdate
            accounts.addItem = originalAdd
            accounts.deleteItem = originalDelete
            accounts.clear("bili")
            accounts.clear("douyu")
            syncAccountMenus()
        }
        currentSite = 3
        let original = #"{"cookie":"SESSDATA=demo","name":"旧账号"}"#
        let renewed = #"{"cookie":"SESSDATA=test","name":"新账号"}"#
        let login: (String) -> Void = { payload in
            self.applyLogin("bili", payload: payload, wanted: "10000", roomSession: self.session, boundToRoom: true)
        }
        accounts.addItem = { _ in errSecAuthFailed }
        login(original)
        precondition(!accounts.isLoggedIn("bili") && welcome.subtitle.contains("无法保存"))
        precondition(fifoBufferedBytes(reader.fileDescriptor) == 0)
        accounts.addItem = originalAdd
        login(original)
        precondition(fifoBufferedBytes(reader.fileDescriptor) > 0)
        let request = try JSONDecoder().decode([String: String].self, from: reader.availableData)
        let value = try JSONDecoder().decode([String: String].self, from: Data(request["value"]!.utf8))
        precondition(request["op"] == "auth" && value == ["wanted": "10000", "payload": original])
        let title = biliAccountMenuItem?.title
        precondition(title?.contains("旧账号") == true)
        accounts.updateItem = { _, _ in errSecInteractionNotAllowed }
        accounts.addItem = { _ in preconditionFailure("Update failure must not replace a record") }
        accounts.deleteItem = { _ in preconditionFailure("An update must not delete a record") }
        login(renewed)
        precondition(welcome.subtitle.contains("无法保存") && accounts.load("bili") == original)
        accounts.deleteItem = { _ in errSecAuthFailed }
        logoutAccount("bili")
        precondition(welcome.subtitle.contains("无法清除") && accounts.load("bili") == original)
        precondition(biliAccountMenuItem?.title == title)
        accounts.updateItem = { _, _ in errSecSuccess }
        accounts.deleteItem = { _ in errSecItemNotFound }
        receive(["kind": "auth", "site": "bili"])
        receive(["kind": "auth", "site": "bili", "payload": " "])
        receive(["kind": "auth", "site": "bili", "payload": "{}"])
        receive(["kind": "auth", "site": "douyu", "payload": #"{"cookie":"dy_auth=test"}"#])
        applyLogin("bili", payload: renewed, wanted: "10000", roomSession: UUID(), boundToRoom: true)
        precondition(accounts.load("bili") == original && !accounts.isLoggedIn("douyu"))
        receive(["kind": "auth", "site": "bili", "payload": renewed])
        precondition(biliAccountMenuItem?.title.contains("新账号") == true)
        receive(["kind": "auth", "site": "bili", "payload": ""])
        precondition(!accounts.isLoggedIn("bili"))
        precondition(fifoBufferedBytes(reader.fileDescriptor) == 0)
        precondition(accounts.save("douyu", payload: #"{"cookie":"dy_auth=test"}"#))
        precondition(accounts.clear("douyu"))
        inputWriter = nil
        login(renewed)
        precondition(accounts.isLoggedIn("bili") && welcome.subtitle.contains("当前房间同步失败"))
        retryChat.isEnabled = true
        reconnectChat()
        precondition(chatStatus.stringValue == "聊天重连失败" && welcome.subtitle.contains("当前房间同步失败"))
        setReloadEnabled(true)
        quality.isEnabled = true
        reloadRoom()
        precondition(!pending && reloadButton.isEnabled && quality.isEnabled && chatStatus.stringValue == "聊天刷新失败")
        print("Account add, update and delete failures, menu consistency and login scope passed")
    }

    func checkChatReading() {
        let original = window.contentView!.bounds.size
        window.contentView!.layoutSubtreeIfNeeded()
        showLatest()
        let clip = scroll.contentView
        let start = clip.bounds.minY - 80
        clip.scroll(to: NSPoint(x: 0, y: start))
        scrollChanged()
        precondition(!chatFollowsBottom && !pinnedToBottom())
        let selection = NSRange(location: chat.textStorage!.length - 100, length: 5)
        window.makeFirstResponder(chat)
        chat.setSelectedRange(selection)
        let text = (chat.string as NSString).substring(with: selection)
        setSidebar(hidden: true)
        appendBatch([["观众", "侧栏收起期间的消息"]])
        setSidebar(hidden: false)
        precondition(chat.selectedRange() == selection && unread == 1)
        precondition(abs(clip.bounds.minY - start) < 0.5)
        setImmersive(true)
        window.setContentSize(NSSize(width: original.width, height: original.height + 320))
        window.contentView?.layoutSubtreeIfNeeded()
        appendBatch([["观众", "全屏时收到\n多行消息"]])
        setImmersive(false)
        window.setContentSize(original)
        window.contentView?.layoutSubtreeIfNeeded()
        windowDidExitFullScreen(Notification(name: NSWindow.didExitFullScreenNotification))
        precondition(!chatFollowsBottom && latestVisible && unread == 2)
        precondition(chat.selectedRange() == selection && abs(clip.bounds.minY - start) < 0.5)
        precondition((chat.string as NSString).substring(with: chat.selectedRange()) == text)
        chat.setSelectedRange(NSRange(location: selection.location, length: 0))
        setMiniMode(true, announce: false)
        appendBatch([["观众", "小窗期间的消息"]])
        setMiniMode(false, announce: false)
        precondition(abs(clip.bounds.minY - start) < 0.5 && unread == 3)
        chat.setSelectedRange(selection)
        showLatest()
        appendBatch([["观众", "主动回到底部后继续跟随"]])
        precondition(chat.selectedRange().length == 0)
        precondition(chatFollowsBottom && pinnedToBottom() && !latestVisible && unread == 0)
        print("Selection, unread count and reading position across sidebar, fullscreen and mini mode passed")
    }

    private func checkInbox() {
        var callbacks = [() -> Void]()
        var delays = [Int]()
        let schedule: RoomEventInbox.Dispatch = { delay, work in
            delays.append(delay)
            callbacks.append(work)
        }
        var items = [RoomEventInbox.Event]()
        let burst = RoomEventInbox(dispatch: schedule) { items = $0 }
        for i in 0..<5000 { burst.submit(["kind": "msg", "text": "序号\(i)"]) }
        precondition(delays == [50] && callbacks.count == 1)
        callbacks.removeFirst()()
        precondition(items.count == Self.chatReadingBufferLimit)
        precondition(items.first?["text"] == "序号3500" && items.last?["text"] == "序号4999")

        let old = roomInbox(dispatch: schedule)
        old.submit(["kind": "msg", "text": "old"])
        old.submit(["kind": "auth", "site": "bili", "payload": #"{"cookie":"SESSDATA=demo"}"#])
        stopNow()
        currentSite = 3
        let inbox = roomInbox(dispatch: schedule)
        for i in 0..<5000 { inbox.submit(["kind": "msg", "text": "序号\(i)"]) }
        precondition(delays == [50, 50, 0, 50] && callbacks.count == 3)
        callbacks.removeFirst()()
        callbacks.removeFirst()()
        precondition(messageCount == 0 && !accounts.isLoggedIn("bili"))
        callbacks.removeFirst()()
        precondition(messageCount == Self.chatReadingBufferLimit && rowLengths.count == Self.chatRetainedLimit)
        precondition(chat.string.hasSuffix("序号4999"))
        let before = messageCount
        inbox.submit(["kind": "msg", "text": "之前"])
        inbox.submit(["kind": "chatError"])
        precondition(callbacks.count == 1)
        callbacks.removeFirst()()
        precondition(chatStatus.stringValue.contains("断开") && messageCount == before + 1)
        inbox.submit(["kind": "chatStatus", "text": "重连中"])
        inbox.submit(["kind": "msg", "text": "  "])
        callbacks.removeFirst()()
        precondition(chatStatus.stringValue == "重连中")
        inbox.submit(["kind": "chatError"])
        inbox.submit(["kind": "msg", "text": "之后"])
        callbacks.removeFirst()()
        precondition(chatStatus.stringValue.isEmpty && messageCount == before + 2 && chat.string.hasSuffix("之后"))
        print("Bounded chat bursts, session isolation and disconnect ordering passed")
    }
}
