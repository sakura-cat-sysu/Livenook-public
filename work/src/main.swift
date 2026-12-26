import Cocoa

let fm = FileManager.default
let resources = Bundle.main.resourceURL!

enum AppIdentity {
    static let name = Bundle.main.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String ?? "Livenook"
    static let supportDirectory = fm.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        .appendingPathComponent("Livenook", isDirectory: true)
}

func label(_ text: String, _ size: CGFloat, _ weight: NSFont.Weight = .regular) -> NSTextField {
    let t = NSTextField(labelWithString: text)
    t.font = .systemFont(ofSize: size, weight: weight)
    t.textColor = .secondaryLabelColor
    t.lineBreakMode = .byTruncatingTail
    t.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
    return t
}

func row(_ items: [NSView], _ spacing: CGFloat = 9) -> NSStackView {
    let view = NSStackView(views: items)
    view.spacing = spacing
    view.orientation = .horizontal
    view.alignment = .centerY
    return view
}

func stretch(_ item: NSView) -> NSView {
    item.setContentHuggingPriority(.init(10), for: .horizontal)
    item.setContentCompressionResistancePriority(.init(10), for: .horizontal)
    return item
}

func symbol(_ icon: String, _ size: CGFloat) -> NSImageView {
    let image =
        NSImage(systemSymbolName: icon, accessibilityDescription: nil)
        ?? NSImage(size: NSSize(width: size, height: size))
    let view = NSImageView(image: image)
    view.symbolConfiguration = .init(pointSize: size, weight: .medium)
    view.contentTintColor = AppPalette.accent
    return view
}

extension NSView {
    func pinToEdges(_ child: NSView) {
        addSubview(child)
        child.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([
            child.topAnchor.constraint(equalTo: topAnchor),
            child.leadingAnchor.constraint(equalTo: leadingAnchor),
            child.trailingAnchor.constraint(equalTo: trailingAnchor),
            child.bottomAnchor.constraint(equalTo: bottomAnchor),
        ])
    }
}

class Companion: NSObject, NSApplicationDelegate, NSWindowDelegate {
    // MARK: - Window and layout

    static let sidebarWidth: CGFloat = 372
    static let normalMinSize = NSSize(width: 930, height: 525)
    static let miniMinSize = NSSize(width: 400, height: 225)
    static let windowAutosaveName = "LivenookIntegrated"

    var window: NSWindow!
    let stage = PlayerStage(frame: .zero)
    let aside = GlassSurface(style: .sidebar, cornerRadius: 0)
    let welcome = StageArt()
    let heading = label(AppIdentity.name, 13.5, .semibold)
    let liveDot = LivePulseDot()
    var asideWidth: NSLayoutConstraint!
    var headerLeading: NSLayoutConstraint!
    var headerTop: NSLayoutConstraint!
    var sideHidden = false
    var previousSidebarHidden = false
    var immersive = false
    var miniMode = false
    var preMiniFrame = NSRect.zero
    var savedMiniFrame = NSRect.zero
    var preMiniSidebarHidden = false
    let upperShade = ScrimGradientView(direction: .topDown, peakAlpha: 0.16)
    let lowerShade = ScrimGradientView(direction: .bottomUp, peakAlpha: 0.22)
    var upperShadeHeight: NSLayoutConstraint!
    var lowerShadeHeight: NSLayoutConstraint!
    let topCluster = GlassCluster(spacing: 10)
    let titlePill = GlassSurface(style: .regular, cornerRadius: 16)
    let windowActionsPill = GlassSurface(style: .regular, cornerRadius: 16, interactive: true)
    let lowerDock = GlassSurface(style: .regular, cornerRadius: 18, interactive: true)
    let miniDock = GlassSurface(style: .regular, cornerRadius: 18, interactive: true)
    let stageToast = StageToast()
    var toastTimer: Timer?
    var toastIsLoading = false
    var toastGeneration = 0
    var controls = [NSView]()
    var hudVisible = false
    var hudGeneration = 0
    var sidebarGeneration = 0
    var motionMonitor: Any?
    var idleTimer: Timer?
    var idleCursorHidden = false
    var localKeys: Any?
    var focusObservers = [NSObjectProtocol]()

    // MARK: - Room selection and favorites

    let sitePicker = ChoicePicker(frame: .zero)
    let entry = NSTextField()
    let linkError = label("", 12)
    var linkErrorHeight: NSLayoutConstraint?
    let play = GlassPillButton(frame: .zero)
    let pin = GlassIconButton(frame: .zero)
    var windowPinned = false
    let library = RoomLibrary()
    let folder = GlassPillButton(frame: .zero)
    let star = GlassIconButton(frame: .zero)
    let checks = StatusChecks()
    let roomList = RoomList()
    let listPopover = NSPopover()
    var refreshFavoriteEditor: (() -> Void)?

    // MARK: - Room session

    var currentInput = ""
    var currentSite = -1
    var authorName = ""
    var roomHeading = AppIdentity.name
    var url: URL?
    var platformName: String { RoomLink.names.indices.contains(currentSite) ? RoomLink.names[currentSite] : "" }
    var runner: Process?
    var inputWriter: FileHandle?
    var session = UUID()
    var pending = false

    // MARK: - Playback and timeline

    let decoder = Playback()
    var ticker: Timer?
    var mediaPath: URL?
    var mediaID = UUID()
    var mediaOffset = 0
    var activeMedia = false
    var awaitingFrame = false
    var recovery = PlaybackRecovery()
    var pollingDecoder = false
    var lastDecoded: Int?
    var paused = false
    var muted = false
    var rememberedVolume = 65
    var followingLive = true
    var directPlayback = false
    var currentTime = 0
    var beginTime = 0
    var endTime = 0
    var ended = false
    var statusTime = 0.0

    // MARK: - Player controls

    let pauseButton = GlassIconButton(frame: .zero)
    let muteButton = GlassIconButton(frame: .zero)
    let zoomButton = GlassIconButton(frame: .zero)
    let miniButton = GlassIconButton(frame: .zero)
    let sideButton = GlassIconButton(frame: .zero)
    let miniPauseButton = GlassIconButton(frame: .zero)
    let miniReloadButton = GlassIconButton(frame: .zero)
    let miniDanmakuButton = GlassIconButton(frame: .zero)
    let miniMuteButton = GlassIconButton(frame: .zero)
    let miniVolume = NSSlider(value: 65, minValue: 0, maxValue: 100, target: nil, action: nil)
    var miniMenuItem: NSMenuItem?
    var decodedSize: (UInt32, UInt32) = (0, 0)
    let volume = NSSlider(value: 65, minValue: 0, maxValue: 100, target: nil, action: nil)
    let quality = ChoicePicker(frame: .zero)
    var qualityKeys = [String]()
    var qualityLocked = Set<String>()
    var qualityLoggedIn = false
    var qualityLogoutIndex: Int?
    var deferredQuality: [String: String]?
    let reloadButton = GlassIconButton(frame: .zero)
    let buttons = NSView()
    var wideBar = [NSLayoutConstraint]()
    var narrowBar = [NSLayoutConstraint]()
    let live = GlassPillButton(frame: .zero)
    let scale = ReplaySlider(value: 0, minValue: 0, maxValue: 1, target: nil, action: nil)
    let history = label("可回看 00:00", 11)
    let position = label("未播放", 11, .medium)

    // MARK: - Chat display

    let source = label("实时聊天", 13.5, .semibold)
    let chatStatus = label("", 12)
    let retryChat = GlassPillButton(frame: .zero)
    let external = GlassPillButton(frame: .zero)
    let content = NSView()
    let scroll = NSScrollView()
    let chat = ChatTextView()
    let placeholder = label("等待连接", 14, .medium)
    let hint = label("连接后在这里查看实时聊天。", 12)
    var blank: NSStackView!
    let latestPill = GlassSurface(style: .regular, cornerRadius: 14, interactive: true)
    let latest = GlassPillButton(frame: .zero)
    var latestVisible = false
    var latestGeneration = 0
    var chatBottom: NSLayoutConstraint?
    var chatFooter: NSStackView!
    var rowLengths = [Int]()
    var messageCount = 0
    var unread = 0
    var adding = false
    var chatFollowsBottom = true
    var chatReadingY: CGFloat?
    var lastChatViewportSize = NSSize.zero

    // MARK: - Danmaku overlay

    let danmakuStore = DanmakuStore()
    let danmakuFilter = DanmakuFilter()
    let danmaku = DanmakuOverlay(frame: .zero)
    let danmakuButton = GlassIconButton(frame: .zero)
    let danmakuSettingsButton = GlassIconButton(frame: .zero)
    let danmakuPopover = NSPopover()
    var danmakuSettingsController: DanmakuSettingsController?
    var danmakuMenuItem: NSMenuItem?

    // MARK: - Optional platform accounts

    let accounts = AccountStore()
    var loginSheet: QRLoginSheet?
    var biliAccountMenuItem: NSMenuItem?
    var douyuAccountMenuItem: NSMenuItem?

    // MARK: - Application lifecycle

    func applicationDidFinishLaunching(_ note: Notification) {
        setupMenus()
        setupWindow()
        setupSidebar()
        setupStage(window.contentView!)
        setupDanmaku()
        #if QA
            window.orderBack(nil)
            testRun()
        #else
            window.makeKeyAndOrderFront(nil)
            syncHeaderInsets()
            syncWindowControls()
            window.makeFirstResponder(entry)
            NSApp.activate(ignoringOtherApps: true)
        #endif
    }

    private func setupMenus() {
        let menus = NSMenu()
        let mainItem = menus.addItem(withTitle: AppIdentity.name, action: nil, keyEquivalent: "")
        let mainMenu = NSMenu(title: AppIdentity.name)
        mainMenu.addItem(
            withTitle: "退出 \(AppIdentity.name)", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        mainItem.submenu = mainMenu
        let editItem = menus.addItem(withTitle: "编辑", action: nil, keyEquivalent: "")
        let edit = NSMenu(title: "编辑")
        for (name, sel, key) in [
            ("撤销", "undo:", "z"), ("剪切", "cut:", "x"), ("复制", "copy:", "c"), ("粘贴", "paste:", "v"),
            ("全选", "selectAll:", "a"),
        ] {
            edit.addItem(withTitle: name, action: NSSelectorFromString(sel), keyEquivalent: key)
        }
        editItem.submenu = edit
        let streamItem = menus.addItem(withTitle: "播放", action: nil, keyEquivalent: "")
        let streamMenu = NSMenu(title: "播放")
        streamItem.submenu = streamMenu
        for (name, sel, key) in [("刷新直播和聊天", #selector(reloadRoom), "r"), ("回到直播", #selector(toLive), "]")] {
            streamMenu.addItem(withTitle: name, action: sel, keyEquivalent: key).target = self
        }
        streamMenu.addItem(.separator())
        for (name, sel, key) in [
            ("收藏或编辑直播间", #selector(saveRoom), "d"), ("显示或隐藏右侧栏", #selector(toggleSidebar), "b"),
        ] {
            streamMenu.addItem(withTitle: name, action: sel, keyEquivalent: key).target = self
        }
        let full = streamMenu.addItem(withTitle: "切换视频全屏", action: #selector(zoom), keyEquivalent: "f")
        full.keyEquivalentModifierMask = [.control, .command]
        full.target = self
        let miniItem = streamMenu.addItem(
            withTitle: "小窗模式", action: #selector(toggleMiniMode), keyEquivalent: "p")
        miniItem.keyEquivalentModifierMask = [.shift, .command]
        miniItem.target = self
        miniMenuItem = miniItem
        streamMenu.addItem(.separator())
        let dmToggle = streamMenu.addItem(
            withTitle: "隐藏弹幕", action: #selector(toggleDanmaku), keyEquivalent: "d")
        dmToggle.keyEquivalentModifierMask = [.shift, .command]
        dmToggle.target = self
        danmakuMenuItem = dmToggle
        let dmSettings = streamMenu.addItem(
            withTitle: "弹幕设置…", action: #selector(showDanmakuSettings), keyEquivalent: "")
        dmSettings.target = self
        let accountItem = menus.addItem(withTitle: "账号", action: nil, keyEquivalent: "")
        let accountMenu = NSMenu(title: "账号")
        let biliItem = accountMenu.addItem(
            withTitle: "扫码登录哔哩哔哩…", action: #selector(toggleBiliAccount), keyEquivalent: "")
        biliItem.target = self
        biliAccountMenuItem = biliItem
        let douyuItem = accountMenu.addItem(
            withTitle: "扫码登录斗鱼…", action: #selector(toggleDouyuAccount), keyEquivalent: "")
        douyuItem.target = self
        douyuAccountMenuItem = douyuItem
        accountItem.submenu = accountMenu
        syncAccountMenus()
        NSApp.mainMenu = menus
    }

    private func setupWindow() {
        let frame = NSScreen.main?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1200, height: 800)
        let width = min(frame.width - 54, 1330)
        let height = min(frame.height - 66, max(630, (width - Self.sidebarWidth) * 0.5625 + 150))
        window = NSWindow(
            contentRect: NSRect(
                x: frame.midX - width / 2, y: frame.midY - height / 2, width: width, height: height),
            styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
            backing: .buffered, defer: false)
        window.delegate = self
        window.title = AppIdentity.name
        window.titleVisibility = .hidden
        window.titlebarAppearsTransparent = true
        window.titlebarSeparatorStyle = .none
        window.appearance = NSAppearance(named: .darkAqua)
        window.backgroundColor = NSColor(srgbRed: 0.055, green: 0.062, blue: 0.076, alpha: 1)
        window.setFrameAutosaveName(Self.windowAutosaveName)
        window.isReleasedWhenClosed = false
        window.contentMinSize = Self.normalMinSize
        let visible = Self.visibleNormalFrame(window.frame, screens: NSScreen.screens.map(\.visibleFrame))
        if visible != window.frame { window.setFrame(visible, display: false) }
    }

    private func setupSidebar() {
        aside.layer?.masksToBounds = true
        let root = NSView()
        aside.contentView.addSubview(root)
        root.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([
            root.topAnchor.constraint(equalTo: aside.contentView.topAnchor),
            root.bottomAnchor.constraint(equalTo: aside.contentView.bottomAnchor),
            root.leadingAnchor.constraint(equalTo: aside.contentView.leadingAnchor),
            root.widthAnchor.constraint(equalToConstant: Self.sidebarWidth),
        ])

        let edgeLine = hairline(vertical: true)
        edgeLine.translatesAutoresizingMaskIntoConstraints = false
        aside.contentView.addSubview(edgeLine)
        NSLayoutConstraint.activate([
            edgeLine.leadingAnchor.constraint(equalTo: aside.contentView.leadingAnchor),
            edgeLine.topAnchor.constraint(equalTo: aside.contentView.topAnchor),
            edgeLine.bottomAnchor.constraint(equalTo: aside.contentView.bottomAnchor),
        ])

        source.textColor = .labelColor
        iconButton(pin, "pin", "窗口置顶", #selector(pinWindow), size: 28)
        syncPinButton()
        sitePicker.addItems(withTitles: RoomLink.names)
        sitePicker.selectItem(at: 0)
        sitePicker.onChange = { [weak self] in self?.siteChanged() }
        sitePicker.setAccessibilityLabel("直播平台")
        sitePicker.toolTip = "选择直播平台，默认抖音"
        sitePicker.widthAnchor.constraint(equalToConstant: 88).isActive = true
        sitePicker.heightAnchor.constraint(equalToConstant: 28).isActive = true

        entry.placeholderString = "粘贴链接或输入房间号"
        entry.isEditable = true
        entry.isSelectable = true
        syncEntryTooltip()
        entry.controlSize = .large
        entry.isBezeled = false
        entry.drawsBackground = false
        entry.font = .systemFont(ofSize: 13)
        entry.lineBreakMode = .byTruncatingMiddle
        entry.target = self
        entry.action = #selector(start)
        entry.cell?.isScrollable = true
        entry.focusRingType = .none

        play.title = "播放"
        play.pillStyle = .accent
        play.capsule = false
        play.fixedHeight = 34
        play.horizontalPadding = 12
        play.font = .systemFont(ofSize: 13, weight: .semibold)
        play.toolTip = "打开视频和聊天"
        play.widthAnchor.constraint(equalToConstant: 56).isActive = true
        play.heightAnchor.constraint(equalToConstant: 34).isActive = true
        play.keyEquivalent = "\r"

        retryChat.title = "重连聊天"
        retryChat.pillStyle = .subtle
        retryChat.fixedHeight = 24
        retryChat.horizontalPadding = 9
        retryChat.font = .systemFont(ofSize: 11.5, weight: .medium)
        retryChat.toolTip = "只重新连接聊天，保留当前播放和回看进度"

        external.title = "打开官网"
        external.pillStyle = .subtle
        external.fixedHeight = 24
        external.horizontalPadding = 9
        external.font = .systemFont(ofSize: 11.5, weight: .medium)
        external.toolTip = "在默认浏览器中打开直播间官网"

        for (button, action) in [
            (play, #selector(start)), (external, #selector(openRoom)), (retryChat, #selector(reconnectChat)),
        ] {
            button.target = self
            button.action = action
        }
        external.isEnabled = false
        retryChat.isEnabled = false

        let top = roomToolbar()
        let paste = GlassIconButton(frame: .zero)
        iconButton(paste, "doc.on.clipboard", "粘贴直播间链接", #selector(pasteLink), size: 24)
        paste.contentTintColor = .secondaryLabelColor

        let inputBox = NSView()
        let idleInputBg = NSColor.black.withAlphaComponent(0.26).cgColor
        inputBox.wantsLayer = true
        inputBox.layer?.backgroundColor = idleInputBg
        inputBox.layer?.cornerRadius = 10
        inputBox.layer?.borderWidth = 1
        inputBox.layer?.borderColor = glassHairline.cgColor
        for view in [entry, paste] {
            inputBox.addSubview(view)
            view.translatesAutoresizingMaskIntoConstraints = false
            view.centerYAnchor.constraint(equalTo: inputBox.centerYAnchor).isActive = true
        }
        _ = stretch(entry)
        focusObservers.append(
            contentsOf: observeFocusRing(
                box: inputBox, for: entry, idleBorder: glassHairline.cgColor,
                idleBackground: idleInputBg,
                activeBackground: NSColor.black.withAlphaComponent(0.34).cgColor))
        NSLayoutConstraint.activate([
            inputBox.heightAnchor.constraint(equalToConstant: 34),
            entry.leadingAnchor.constraint(equalTo: inputBox.leadingAnchor, constant: 10),
            entry.trailingAnchor.constraint(equalTo: paste.leadingAnchor, constant: -4),
            paste.trailingAnchor.constraint(equalTo: inputBox.trailingAnchor, constant: -5),
        ])
        let inputs = row([stretch(inputBox), play], 8)

        let divider = hairline()
        let bar = row([source, stretch(NSView()), retryChat, external], 6)

        content.wantsLayer = true
        content.layer?.cornerRadius = 14
        content.layer?.masksToBounds = true
        content.layer?.backgroundColor = NSColor.black.withAlphaComponent(0.36).cgColor
        content.layer?.borderWidth = 0.75
        content.layer?.borderColor = surfaceBorder.cgColor

        chatFooter = row([stretch(chatStatus)], 6)
        root.addSubview(chatFooter)
        chatFooter.translatesAutoresizingMaskIntoConstraints = false
        chatFooter.isHidden = true
        NSLayoutConstraint.activate([
            chatFooter.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            chatFooter.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),
            chatFooter.bottomAnchor.constraint(equalTo: root.bottomAnchor, constant: -12),
            chatFooter.heightAnchor.constraint(equalToConstant: 22),
        ])

        placeholder.textColor = .labelColor
        blank = NSStackView(views: [symbol("bubble.left.and.bubble.right", 30), placeholder, hint])
        blank.orientation = .vertical
        blank.alignment = .centerX
        blank.spacing = 10
        blank.translatesAutoresizingMaskIntoConstraints = false
        content.addSubview(blank)
        NSLayoutConstraint.activate([
            blank.centerXAnchor.constraint(equalTo: content.centerXAnchor),
            blank.centerYAnchor.constraint(equalTo: content.centerYAnchor),
            blank.widthAnchor.constraint(lessThanOrEqualTo: content.widthAnchor, constant: -16),
        ])

        chat.isEditable = false
        chat.isSelectable = true
        chat.drawsBackground = false
        chat.textContainerInset = NSSize(width: 10, height: 8)
        chat.isVerticallyResizable = true
        chat.isHorizontallyResizable = false
        chat.autoresizingMask = [.width]
        chat.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
        chat.textContainer?.containerSize = NSSize(width: 1, height: CGFloat.greatestFiniteMagnitude)
        chat.textContainer?.widthTracksTextView = true
        chat.layoutManager?.allowsNonContiguousLayout = false
        scroll.hasVerticalScroller = true
        scroll.autohidesScrollers = true
        scroll.scrollerStyle = .overlay
        scroll.drawsBackground = false
        chat.setAccessibilityLabel("实时聊天消息")
        scroll.contentView.postsBoundsChangedNotifications = true
        NotificationCenter.default.addObserver(
            self, selector: #selector(scrollChanged), name: NSView.boundsDidChangeNotification,
            object: scroll.contentView)
        scroll.documentView = chat
        content.pinToEdges(scroll)
        scroll.isHidden = true

        latestPill.isCapsule = true
        latestPill.isHidden = true
        latestPill.alphaValue = 0
        latest.title = "↓ 最新消息"
        latest.pillStyle = .ghost
        latest.activeHighlight = true
        latest.fixedHeight = 28
        latest.horizontalPadding = 13
        latest.font = .systemFont(ofSize: 12, weight: .semibold)
        latest.target = self
        latest.action = #selector(showLatest)
        latest.translatesAutoresizingMaskIntoConstraints = false
        latestPill.contentView.pinToEdges(latest)
        latestPill.translatesAutoresizingMaskIntoConstraints = false
        content.addSubview(latestPill)
        NSLayoutConstraint.activate([
            latestPill.centerXAnchor.constraint(equalTo: content.centerXAnchor),
            latestPill.bottomAnchor.constraint(equalTo: content.bottomAnchor, constant: -12),
            latestPill.heightAnchor.constraint(equalToConstant: 28),
        ])

        linkError.textColor = .systemOrange
        linkError.isHidden = true
        linkError.setContentCompressionResistancePriority(.defaultLow, for: .vertical)
        linkErrorHeight = linkError.heightAnchor.constraint(equalToConstant: 0)
        linkErrorHeight?.isActive = true

        let fields: [NSView] = [top, inputs, linkError, divider, bar, content]
        var last = root.topAnchor
        for (i, v) in fields.enumerated() {
            root.addSubview(v)
            v.translatesAutoresizingMaskIntoConstraints = false
            NSLayoutConstraint.activate([
                v.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
                v.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),
                v.topAnchor.constraint(equalTo: last, constant: [14, 12, 0, 14, 12, 10][i]),
            ])
            last = v.bottomAnchor
        }
        chatBottom = last.constraint(equalTo: root.bottomAnchor, constant: -14)
        chatBottom?.isActive = true
        content.heightAnchor.constraint(greaterThanOrEqualToConstant: 120).isActive = true
    }

    func syncPinButton() {
        pin.image = NSImage(
            systemSymbolName: windowPinned ? "pin.fill" : "pin",
            accessibilityDescription: windowPinned ? "取消窗口置顶" : "窗口置顶")
        pin.contentTintColor = windowPinned ? AppPalette.accent : .secondaryLabelColor
        pin.activeFill = windowPinned
        pin.toolTip = windowPinned ? "取消窗口置顶" : "窗口置顶"
        pin.setAccessibilityLabel(windowPinned ? "取消窗口置顶" : "窗口置顶")
    }

    @objc func pinWindow() {
        windowPinned.toggle()
        window.level = windowPinned ? .floating : .normal
        syncPinButton()
        if welcome.isHidden { showToast(windowPinned ? "已开启窗口置顶" : "已取消窗口置顶") }
    }

    @objc func openRoom() { if let url { NSWorkspace.shared.open(url) } }

    func notice(_ text: String, error: Bool = false) {
        welcome.subtitle = text
        welcome.needsDisplay = true
        reloadButton.toolTip = error ? text : "重新连接当前房间，保留回看缓存（⌘R）"
        if text.isEmpty {
            if toastIsLoading { hideToast() }
        } else if welcome.isHidden {
            showToast(text, error: error, loading: text.hasSuffix("…"))
        }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }

    func applicationWillTerminate(_ notification: Notification) {
        if miniMode { setMiniMode(false, announce: false) }
        NotificationCenter.default.removeObserver(self)
        for observer in focusObservers { NotificationCenter.default.removeObserver(observer) }
        focusObservers.removeAll()
        if let localKeys { NSEvent.removeMonitor(localKeys) }
        if let motionMonitor { NSEvent.removeMonitor(motionMonitor) }
        clearIdleTimer()
        toastTimer?.invalidate()
        restorePointer()
        checks.stop()
        danmakuPopover.close()
        danmaku.clear()
        closeLoginSheet()
        stopNow()
    }
}

let app = NSApplication.shared
let controller = Companion()
signal(SIGPIPE, SIG_IGN)
app.delegate = controller
app.setActivationPolicy(.regular)
app.run()
