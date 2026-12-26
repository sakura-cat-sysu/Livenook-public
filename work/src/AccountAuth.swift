import Cocoa
import CoreImage
import Security

final class AccountStore {
    static let supportedSites = ["bili", "douyu"]
    private let service = Bundle.main.bundleIdentifier ?? "local.sakura.livenook"
    private var cache = [String: String]()
    private var loaded = Set<String>()

    #if QA
        // Exercise the same commit path without accessing a user's keychain.
        var updateItem: (CFDictionary, CFDictionary) -> OSStatus = { _, _ in errSecItemNotFound }
        var addItem: (CFDictionary) -> OSStatus = { _ in errSecSuccess }
        var deleteItem: (CFDictionary) -> OSStatus = { _ in errSecSuccess }
    #else
        private let updateItem = SecItemUpdate
        private let addItem: (CFDictionary) -> OSStatus = { SecItemAdd($0, nil) }
        private let deleteItem = SecItemDelete
    #endif

    private func keychainQuery(for site: String) -> [String: Any] {
        [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: "auth-\(site)",
        ]
    }

    func load(_ site: String) -> String? {
        guard Self.supportedSites.contains(site) else { return nil }
        if loaded.contains(site) { return cache[site] }
        #if QA
            return cache[site]
        #else
            var query = keychainQuery(for: site)
            query[kSecReturnData as String] = true
            query[kSecMatchLimit as String] = kSecMatchLimitOne
            var item: CFTypeRef?
            let status = SecItemCopyMatching(query as CFDictionary, &item)
            if status == errSecItemNotFound { loaded.insert(site) }
            if status == errSecSuccess, let data = item as? Data,
                let text = String(data: data, encoding: .utf8), !text.isEmpty
            {
                loaded.insert(site)
                cache[site] = text
                return text
            }
            return nil
        #endif
    }

    // Reject malformed refreshes before replacing a usable login. Only an explicit logout clears it.
    private func valid(_ data: Data, site: String) -> Bool {
        guard let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
            let cookie = object["cookie"] as? String
        else { return false }
        let keys = Set(
            cookie.split(separator: ";").compactMap { pair -> String? in
                let parts = pair.split(separator: "=", maxSplits: 1, omittingEmptySubsequences: false)
                guard parts.count == 2, !parts[1].trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
                    return nil
                }
                return parts[0].trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            })
        if site == "bili" { return keys.contains("sessdata") }
        let renewable = ["did", "ltp0"].allSatisfy {
            (object[$0] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty == false
        }
        return renewable || !keys.isDisjoint(with: ["acf_jwt_token", "acf_auth", "dy_auth"])
    }

    func save(_ site: String, payload: String) -> Bool {
        guard Self.supportedSites.contains(site) else { return false }
        let trimmed = payload.trimmingCharacters(in: .whitespacesAndNewlines)
        let data = Data(trimmed.utf8)
        guard valid(data, site: site) else { return false }
        let query = keychainQuery(for: site)
        let status = updateItem(query as CFDictionary, [kSecValueData as String: data] as CFDictionary)
        if status == errSecItemNotFound {
            var attrs = query
            attrs[kSecValueData as String] = data
            attrs[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
            guard addItem(attrs as CFDictionary) == errSecSuccess else { return false }
        } else if status != errSecSuccess {
            return false
        }
        cache[site] = trimmed
        loaded.insert(site)
        return true
    }

    @discardableResult
    func clear(_ site: String) -> Bool {
        guard Self.supportedSites.contains(site) else { return false }
        let status = deleteItem(keychainQuery(for: site) as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { return false }
        cache.removeValue(forKey: site)
        loaded.insert(site)
        return true
    }

    func isLoggedIn(_ site: String) -> Bool { load(site) != nil }

    func accountName(_ site: String) -> String {
        guard let raw = load(site), let data = raw.data(using: .utf8),
            let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
            let name = obj["name"] as? String
        else { return "" }
        return name.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}

private func renderQRCode(_ text: String, size: CGFloat) -> NSImage? {
    guard let data = text.data(using: .utf8), let filter = CIFilter(name: "CIQRCodeGenerator") else { return nil }
    filter.setValue(data, forKey: "inputMessage")
    filter.setValue("M", forKey: "inputCorrectionLevel")
    guard let ci = filter.outputImage else { return nil }
    let rep = NSCIImageRep(ciImage: ci)
    return NSImage(size: NSSize(width: size, height: size), flipped: false) { rect in
        NSGraphicsContext.current?.imageInterpolation = .none
        rep.draw(in: rect)
        return true
    }
}

final class QRLoginSheet: NSWindowController {
    let site: String
    let boundToRoom: Bool
    private let onSuccess: (String) -> Void
    private let onDismiss: () -> Void
    private let qrView = NSImageView()
    private let qrOverlay = NSView()
    private let spinner = NSProgressIndicator()
    private let statusLabel = label("正在获取二维码…", 12, .medium)
    private let refreshButton = GlassPillButton(frame: .zero)
    private let cancelButton = GlassPillButton(frame: .zero)
    private var worker: Process?
    private var inputWriter: FileHandle?
    private var finished = false

    init(
        site: String,
        platformName: String,
        targetName: String,
        boundToRoom: Bool,
        onSuccess: @escaping (String) -> Void,
        onDismiss: @escaping () -> Void
    ) {
        self.site = site
        self.boundToRoom = boundToRoom
        self.onSuccess = onSuccess
        self.onDismiss = onDismiss
        let panel = NSPanel(
            contentRect: NSRect(x: 0, y: 0, width: 324, height: 404),
            styleMask: [.titled],
            backing: .buffered,
            defer: false)
        panel.appearance = NSAppearance(named: .darkAqua)
        panel.backgroundColor = .clear
        panel.isOpaque = false
        panel.titleVisibility = .hidden
        panel.titlebarAppearsTransparent = true
        panel.isMovable = false
        super.init(window: panel)
        buildUI(platformName: platformName, targetName: targetName)
    }

    required init?(coder: NSCoder) { fatalError() }

    private func buildUI(platformName: String, targetName: String) {
        guard let host = window?.contentView else { return }
        let surface = GlassSurface(style: .sheet, cornerRadius: 0)
        host.pinToEdges(surface)
        let root = surface.contentView
        let heading = label("登录" + platformName, 16, .semibold)
        heading.textColor = .labelColor
        heading.alignment = .center
        let subtext =
            targetName.isEmpty
            ? "扫码登录后可解锁该平台全部画质" : "扫码登录后解锁「\(targetName)」等全部画质"
        let subtitle = label(subtext, 12)
        subtitle.alignment = .center
        subtitle.maximumNumberOfLines = 2
        subtitle.lineBreakMode = .byWordWrapping

        let card = NSView()
        card.wantsLayer = true
        card.layer?.backgroundColor = NSColor.white.cgColor
        card.layer?.cornerRadius = 14
        card.layer?.masksToBounds = true

        qrView.imageScaling = .scaleProportionallyUpOrDown
        qrOverlay.wantsLayer = true
        qrOverlay.layer?.backgroundColor = NSColor.black.withAlphaComponent(0.58).cgColor
        qrOverlay.isHidden = true

        spinner.style = .spinning
        spinner.controlSize = .regular
        spinner.startAnimation(nil)

        for v in [qrView, qrOverlay, spinner] {
            card.addSubview(v)
            v.translatesAutoresizingMaskIntoConstraints = false
        }
        NSLayoutConstraint.activate([
            card.widthAnchor.constraint(equalToConstant: 204),
            card.heightAnchor.constraint(equalToConstant: 204),
            qrView.topAnchor.constraint(equalTo: card.topAnchor, constant: 12),
            qrView.bottomAnchor.constraint(equalTo: card.bottomAnchor, constant: -12),
            qrView.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 12),
            qrView.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -12),
            qrOverlay.topAnchor.constraint(equalTo: card.topAnchor),
            qrOverlay.bottomAnchor.constraint(equalTo: card.bottomAnchor),
            qrOverlay.leadingAnchor.constraint(equalTo: card.leadingAnchor),
            qrOverlay.trailingAnchor.constraint(equalTo: card.trailingAnchor),
            spinner.centerXAnchor.constraint(equalTo: card.centerXAnchor),
            spinner.centerYAnchor.constraint(equalTo: card.centerYAnchor),
        ])

        statusLabel.alignment = .center
        statusLabel.maximumNumberOfLines = 2
        statusLabel.lineBreakMode = .byWordWrapping

        refreshButton.title = "刷新二维码"
        refreshButton.pillStyle = .accent
        refreshButton.fixedHeight = 30
        refreshButton.horizontalPadding = 14
        refreshButton.target = self
        refreshButton.action = #selector(refreshQR)
        cancelButton.title = "取消"
        cancelButton.pillStyle = .subtle
        cancelButton.fixedHeight = 30
        cancelButton.horizontalPadding = 16
        cancelButton.target = self
        cancelButton.action = #selector(cancelLogin)
        cancelButton.keyEquivalent = "\u{1b}"
        let actions = row([refreshButton, cancelButton], 10)

        let stack = NSStackView(views: [heading, subtitle, card, statusLabel, actions])
        stack.orientation = .vertical
        stack.alignment = .centerX
        stack.spacing = 12
        stack.setCustomSpacing(6, after: heading)
        stack.setCustomSpacing(16, after: subtitle)
        stack.setCustomSpacing(16, after: statusLabel)
        stack.translatesAutoresizingMaskIntoConstraints = false
        root.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 24),
            stack.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -24),
            stack.centerYAnchor.constraint(equalTo: root.centerYAnchor),
            subtitle.widthAnchor.constraint(lessThanOrEqualToConstant: 276),
            statusLabel.widthAnchor.constraint(lessThanOrEqualToConstant: 276),
        ])
    }

    func start() {
        guard PythonBridge.available("auth_live.py") else {
            showFailure(PythonBridge.unavailable)
            return
        }
        let inPipe = Pipe()
        let outPipe = Pipe()
        let process = PythonBridge.process("auth_live.py", arguments: [site], input: inPipe, output: outPipe)
        do {
            try process.run()
            worker = process
            inputWriter = inPipe.fileHandleForWriting
        } catch {
            showFailure("无法启动扫码登录程序，请稍后重试。")
            return
        }
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            PythonBridge.readLines([String: String].self, from: outPipe) { event in
                DispatchQueue.main.async { [weak self] in
                    guard let self, self.worker === process else { return }
                    self.handle(event)
                }
            }
            DispatchQueue.main.async { [weak self] in
                guard let self, self.worker === process, !self.finished else { return }
                self.showFailure("登录连接已断开，请点击刷新重试。")
            }
        }
    }

    private func handle(_ event: [String: String]) {
        guard !finished else { return }
        switch event["kind"] {
        case "qr":
            guard let url = event["url"], let image = renderQRCode(url, size: 180) else {
                showFailure("二维码渲染失败，请点击刷新重试。")
                return
            }
            spinner.stopAnimation(nil)
            spinner.isHidden = true
            qrOverlay.isHidden = true
            qrView.alphaValue = GlassMotion.prefersInstant ? 1 : 0
            qrView.image = image
            GlassMotion.animate(GlassMotion.normal, timing: GlassMotion.easeOut) {
                qrView.animator().alphaValue = 1
            }
            statusLabel.textColor = .secondaryLabelColor
            statusLabel.stringValue = event["text"] ?? "请使用手机 App 扫码登录"
            refreshButton.isEnabled = true
        case "status":
            let state = event["state"] ?? ""
            statusLabel.stringValue = event["text"] ?? ""
            if state == "scanned" {
                statusLabel.textColor = AppPalette.accent
            } else if state == "expired" {
                statusLabel.textColor = .systemOrange
                qrOverlay.isHidden = false
                refreshButton.isEnabled = true
            }
        case "error":
            showFailure(event["text"] ?? "获取二维码失败，请点击刷新重试。")
        case "done":
            guard let payload = event["payload"], !payload.isEmpty else {
                showFailure("未收到有效登录凭据，请点击刷新重试。")
                return
            }
            finished = true
            stopWorker(sendCancel: false)
            onSuccess(payload)
        default: break
        }
    }

    private func showFailure(_ text: String) {
        spinner.stopAnimation(nil)
        spinner.isHidden = true
        qrOverlay.isHidden = qrView.image == nil
        statusLabel.textColor = .systemOrange
        statusLabel.stringValue = text
        refreshButton.isEnabled = true
    }

    private func sendOp(_ op: String) {
        guard let writer = inputWriter, worker?.isRunning == true else { return }
        if var data = try? JSONEncoder().encode(["op": op]) {
            data.append(10)
            try? writer.write(contentsOf: data)
        }
    }

    @objc private func refreshQR() {
        guard !finished else { return }
        qrOverlay.isHidden = true
        spinner.isHidden = false
        spinner.startAnimation(nil)
        statusLabel.textColor = .secondaryLabelColor
        statusLabel.stringValue = "正在刷新二维码…"
        refreshButton.isEnabled = false
        if worker?.isRunning == true {
            sendOp("refresh")
        } else {
            stopWorker(sendCancel: false)
            start()
        }
    }

    @objc private func cancelLogin() {
        closeCleanly()
        onDismiss()
    }

    func closeCleanly() {
        finished = true
        stopWorker(sendCancel: true)
    }

    private func stopWorker(sendCancel: Bool) {
        if sendCancel { sendOp("cancel") }
        try? inputWriter?.close()
        inputWriter = nil
        guard let process = worker else { return }
        worker = nil
        if process.isRunning {
            if sendCancel {
                DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 0.5) {
                    if process.isRunning { process.terminate() }
                }
            } else {
                process.terminate()
            }
        }
    }
}

extension Companion {
    var currentSiteCode: String {
        RoomLink.platforms.indices.contains(currentSite) ? RoomLink.platforms[currentSite].code : ""
    }

    func siteDisplayName(_ code: String) -> String {
        RoomLink.platforms.first(where: { $0.code == code })?.name ?? code
    }

    func syncAccountMenus() {
        updateAccountMenuItem(biliAccountMenuItem, site: "bili")
        updateAccountMenuItem(douyuAccountMenuItem, site: "douyu")
    }

    private func updateAccountMenuItem(_ item: NSMenuItem?, site: String) {
        guard let item else { return }
        let name = siteDisplayName(site)
        if accounts.isLoggedIn(site) {
            let nick = accounts.accountName(site)
            item.title = nick.isEmpty ? "退出\(name)登录" : "退出\(name)登录（\(nick)）"
        } else {
            item.title = "扫码登录\(name)…"
        }
    }

    @objc func toggleBiliAccount() { toggleAccount("bili") }
    @objc func toggleDouyuAccount() { toggleAccount("douyu") }

    private func toggleAccount(_ site: String) {
        if accounts.isLoggedIn(site) {
            logoutAccount(site)
        } else {
            presentLogin(for: site, targetKey: "", targetName: "", boundToRoom: false)
        }
    }

    func presentLogin(for site: String, targetKey: String, targetName: String, boundToRoom: Bool) {
        guard AccountStore.supportedSites.contains(site), loginSheet == nil, window.attachedSheet == nil else {
            return
        }
        let roomSession = session
        let controller = QRLoginSheet(
            site: site,
            platformName: siteDisplayName(site),
            targetName: targetName,
            boundToRoom: boundToRoom,
            onSuccess: { [weak self] payload in
                guard let self else { return }
                self.closeLoginSheet()
                self.applyLogin(
                    site, payload: payload, wanted: targetKey, roomSession: roomSession,
                    boundToRoom: boundToRoom)
            },
            onDismiss: { [weak self] in self?.closeLoginSheet() })
        guard let sheet = controller.window else { return }
        loginSheet = controller
        window.beginSheet(sheet) { [weak self] _ in
            guard let self, self.loginSheet === controller else { return }
            controller.closeCleanly()
            self.loginSheet = nil
        }
        controller.start()
    }

    func closeLoginSheet(onlyRoomBound: Bool = false) {
        guard let controller = loginSheet else { return }
        if onlyRoomBound && !controller.boundToRoom { return }
        controller.closeCleanly()
        loginSheet = nil
        if let sheet = controller.window, window.attachedSheet === sheet {
            window.endSheet(sheet)
        }
    }

    private func updateAccount(_ site: String, payload: String?) -> Bool {
        guard AccountStore.supportedSites.contains(site) else { return false }
        let saved = payload.map { accounts.save(site, payload: $0) } ?? accounts.clear(site)
        guard saved else {
            let action = payload == nil ? "清除" : "保存"
            notice("无法\(action)\(siteDisplayName(site))的本机登录信息，请检查钥匙串权限后重试。", error: true)
            return false
        }
        syncAccountMenus()
        return true
    }

    func applyLogin(_ site: String, payload: String, wanted: String, roomSession: UUID, boundToRoom: Bool) {
        let matches = currentSiteCode == site && session == roomSession
        guard !boundToRoom || matches, updateAccount(site, payload: payload) else { return }
        if matches && runner?.isRunning == true {
            sendAuth(payload, wanted: wanted)
        } else {
            notice("已登录\(siteDisplayName(site))，观看该平台直播时将自动请求可用画质。")
        }
    }

    func logoutAccount(_ site: String) {
        guard updateAccount(site, payload: nil) else { return }
        if currentSiteCode == site, runner?.isRunning == true {
            guard sendAuth("", wanted: "") else { return }
            notice("已退出\(siteDisplayName(site))登录，正在切换回游客画质。")
        } else {
            notice("已退出\(siteDisplayName(site))登录。")
        }
    }

    @discardableResult
    func sendAuth(_ payload: String, wanted: String) -> Bool {
        let value: String
        if payload.isEmpty {
            value = ""
        } else if let data = try? JSONEncoder().encode(["payload": payload, "wanted": wanted]),
            let encoded = String(data: data, encoding: .utf8)
        {
            value = encoded
        } else {
            value = payload
        }
        guard command("auth", value) else {
            notice("本地登录状态已更新，当前房间同步失败，请重新播放。", error: true)
            return false
        }
        return true
    }

    func handleAuthEvent(_ event: [String: String]) {
        guard let site = event["site"], site == currentSiteCode, let payload = event["payload"] else { return }
        _ = updateAccount(site, payload: payload.isEmpty ? nil : payload)
    }
}
