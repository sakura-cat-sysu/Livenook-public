import Cocoa
import QuartzCore

final class PlayerStage: NSView {
    var pointerChanged: ((Bool) -> Void)?
    var pointerMoved: (() -> Void)?

    override init(frame: NSRect) {
        super.init(frame: frame)
        addTrackingArea(
            NSTrackingArea(
                rect: .zero,
                options: [
                    .mouseEnteredAndExited, .mouseMoved, .inVisibleRect, .activeAlways, .enabledDuringMouseDrag,
                ],
                owner: self, userInfo: nil))
    }

    required init?(coder: NSCoder) { fatalError() }
    override func mouseEntered(with event: NSEvent) { pointerChanged?(true) }
    override func mouseExited(with event: NSEvent) { pointerChanged?(false) }

    override func mouseMoved(with event: NSEvent) {
        super.mouseMoved(with: event)
        pointerMoved?()
    }
}

class ReplaySlider: NSSlider {
    var isTrackingDrag = false

    override func mouseDown(with event: NSEvent) {
        isTrackingDrag = true
        defer { isTrackingDrag = false }
        super.mouseDown(with: event)
    }
}

final class StageToast: NSView {
    private let surface = GlassSurface(style: .regular, cornerRadius: 15, interactive: false)
    private let dot = LivePulseDot()
    private let textLabel = label("", 12.5, .medium)

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        isHidden = true
        alphaValue = 0

        surface.isCapsule = true
        surface.passthrough = true
        surface.contentView.clipsToBounds = true
        pinToEdges(surface)

        dot.translatesAutoresizingMaskIntoConstraints = false
        textLabel.textColor = .white
        textLabel.lineBreakMode = .byTruncatingTail
        textLabel.maximumNumberOfLines = 1
        textLabel.usesSingleLineMode = true
        textLabel.setContentCompressionResistancePriority(.init(490), for: .horizontal)
        textLabel.setContentHuggingPriority(.init(491), for: .horizontal)
        textLabel.translatesAutoresizingMaskIntoConstraints = false

        surface.contentView.addSubview(dot)
        surface.contentView.addSubview(textLabel)
        NSLayoutConstraint.activate([
            heightAnchor.constraint(equalToConstant: 30),
            dot.widthAnchor.constraint(equalToConstant: 7),
            dot.heightAnchor.constraint(equalToConstant: 7),
            dot.leadingAnchor.constraint(equalTo: surface.contentView.leadingAnchor, constant: 13),
            dot.centerYAnchor.constraint(equalTo: surface.contentView.centerYAnchor),
            textLabel.leadingAnchor.constraint(equalTo: dot.trailingAnchor, constant: 8),
            textLabel.trailingAnchor.constraint(equalTo: surface.contentView.trailingAnchor, constant: -14),
            textLabel.centerYAnchor.constraint(equalTo: surface.contentView.centerYAnchor),
            textLabel.widthAnchor.constraint(lessThanOrEqualToConstant: 420),
        ])
    }

    required init?(coder: NSCoder) { fatalError() }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    func configure(_ text: String, error: Bool, loading: Bool = false) {
        textLabel.stringValue = text
        textLabel.invalidateIntrinsicContentSize()
        dot.configure(color: error ? .systemOrange : AppPalette.accent, pulse: loading)
        needsLayout = true
        superview?.needsLayout = true
    }
}

final class StageArt: NSView {
    static let prompt = "在右侧输入链接或房间号，确认平台后播放。"
    var clicked: (() -> Void)?
    var subtitle = StageArt.prompt {
        didSet {
            subtitleLabel.stringValue = subtitle
            needsDisplay = true
        }
    }

    private let medallion = GlassSurface(style: .regular, cornerRadius: 34, interactive: true)
    private let playIcon = NSImageView()
    private let titleLabel = label(AppIdentity.name, 19, .semibold)
    private let subtitleLabel = label(StageArt.prompt, 13.5, .regular)
    private var hovered = false

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        medallion.isCapsule = true
        medallion.passthrough = true
        medallion.translatesAutoresizingMaskIntoConstraints = false

        let symbolImg = NSImage(systemSymbolName: "play.fill", accessibilityDescription: "播放")
        playIcon.image = symbolImg
        playIcon.symbolConfiguration = .init(pointSize: 24, weight: .semibold)
        playIcon.contentTintColor = AppPalette.accent
        playIcon.translatesAutoresizingMaskIntoConstraints = false
        medallion.contentView.addSubview(playIcon)

        titleLabel.textColor = NSColor.white.withAlphaComponent(0.94)
        titleLabel.alignment = .center
        subtitleLabel.textColor = NSColor.white.withAlphaComponent(0.68)
        subtitleLabel.alignment = .center
        subtitleLabel.maximumNumberOfLines = 2
        subtitleLabel.lineBreakMode = .byWordWrapping

        let stack = NSStackView(views: [medallion, titleLabel, subtitleLabel])
        stack.orientation = .vertical
        stack.alignment = .centerX
        stack.spacing = 10
        stack.setCustomSpacing(18, after: medallion)
        stack.translatesAutoresizingMaskIntoConstraints = false
        addSubview(stack)

        NSLayoutConstraint.activate([
            medallion.widthAnchor.constraint(equalToConstant: 68),
            medallion.heightAnchor.constraint(equalToConstant: 68),
            playIcon.centerXAnchor.constraint(equalTo: medallion.contentView.centerXAnchor, constant: 2),
            playIcon.centerYAnchor.constraint(equalTo: medallion.contentView.centerYAnchor),
            stack.centerXAnchor.constraint(equalTo: centerXAnchor),
            stack.centerYAnchor.constraint(equalTo: centerYAnchor, constant: -6),
            subtitleLabel.widthAnchor.constraint(lessThanOrEqualTo: widthAnchor, constant: -56),
        ])
    }

    required init?(coder: NSCoder) { fatalError() }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        installHoverTracking(options: [.activeInKeyWindow, .mouseEnteredAndExited, .inVisibleRect])
    }

    override func mouseEntered(with event: NSEvent) {
        hovered = true
        GlassMotion.springScale(medallion.layer, in: medallion.bounds, to: 1.05, stiffness: 300, damping: 22)
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        hovered = false
        GlassMotion.springScale(medallion.layer, in: medallion.bounds, to: 1.0, stiffness: 300, damping: 22)
        needsDisplay = true
    }

    override func mouseDown(with event: NSEvent) { clicked?() }

    override func draw(_ rect: NSRect) {
        let bg = NSColor(srgbRed: 0.036, green: 0.043, blue: 0.056, alpha: 1)
        NSBezierPath(rect: bounds).addClip()
        bg.setFill()
        bounds.fill()

        let center = NSPoint(x: bounds.midX, y: bounds.midY + 36)
        let glowAlpha: CGFloat = hovered ? 0.24 : 0.16
        let innerGlow = AppPalette.stageGlowInner.withAlphaComponent(glowAlpha)
        let midGlow = AppPalette.stageGlowOuter.withAlphaComponent(glowAlpha * 0.55)
        if let aurora = NSGradient(colorsAndLocations: (innerGlow, 0.0), (midGlow, 0.45), (bg, 1.0)) {
            aurora.draw(
                fromCenter: center, radius: 0, toCenter: center, radius: max(bounds.width, bounds.height) * 0.52,
                options: [])
        }

        for ring in [62.0, 96.0, 134.0] as [CGFloat] {
            let alpha: CGFloat = hovered ? 0.075 : 0.045
            let path = NSBezierPath(
                ovalIn: NSRect(x: center.x - ring, y: center.y - ring, width: ring * 2, height: ring * 2))
            path.lineWidth = 0.8
            AppPalette.accent.withAlphaComponent(alpha * (1.0 - (ring - 62) / 110)).setStroke()
            path.stroke()
        }
    }
}

extension Companion {
    func setPauseEnabled(_ enabled: Bool) {
        pauseButton.isEnabled = enabled
        miniPauseButton.isEnabled = enabled
    }

    func setReloadEnabled(_ enabled: Bool) {
        reloadButton.isEnabled = enabled
        miniReloadButton.isEnabled = enabled
    }

    func resetControls() {
        deferredQuality = nil
        quality.removeAllItems()
        quality.single = false
        quality.addItem(withTitle: "画质")
        qualityKeys = []
        qualityLocked = []
        qualityLoggedIn = false
        qualityLogoutIndex = nil
        decodedSize = (0, 0)
        syncQualityTooltip()
        quality.isEnabled = false
        setReloadEnabled(false)
        live.isEnabled = false
        live.pillStyle = .ghost
        live.activeHighlight = false
        scale.isEnabled = false
        scale.minValue = 0
        scale.maxValue = 1
        scale.doubleValue = 0
        position.stringValue = "未播放"
        position.textColor = .secondaryLabelColor
        history.stringValue = "可回看 00:00"
        pending = false
        ended = false
        statusTime = 0
        followingLive = true
        directPlayback = false
        beginTime = 0
        currentTime = 0
        endTime = 0
        currentInput = ""
        currentSite = -1
        syncLiveDot()
    }

    func syncLiveDot() {
        if activeMedia && !paused && !ended && followingLive {
            liveDot.configure(color: AppPalette.accent, pulse: true)
        } else if activeMedia && (paused || !followingLive) {
            liveDot.configure(color: .systemOrange, pulse: false)
        } else if awaitingFrame || pending {
            liveDot.configure(color: AppPalette.accent, pulse: true)
        } else {
            liveDot.configure(color: NSColor.white.withAlphaComponent(0.32), pulse: false)
        }
    }

    @objc func toLive() {
        guard live.isEnabled else { return }
        moveTo(-1)
    }

    @objc func didSeek() {
        let target = beginTime + Int((Double(endTime - beginTime) * scale.doubleValue).rounded())
        moveTo(scale.doubleValue >= 0.997 || target >= endTime - 400 ? -1 : target)
    }

    func moveTo(_ target: Int) {
        followingLive = target < 0
        danmaku.setReplayHidden(!followingLive)
        currentTime = followingLive ? endTime : min(endTime, max(beginTime, target))
        lastDecoded = nil
        statusTime = ProcessInfo.processInfo.systemUptime + 1.2
        scale.doubleValue =
            followingLive ? 1 : Double(currentTime - beginTime) / Double(max(1, endTime - beginTime))
        syncLiveButtonStyle()
        syncLiveDot()
        command("seek", String(target))
    }

    func duration(_ ms: Int) -> String {
        let sec = max(ms, 0) / 1000
        return String(format: "%02d:%02d", sec / 60, sec % 60)
    }

    private func syncLiveButtonStyle() {
        let highlight = live.isEnabled && (!followingLive || ended)
        live.pillStyle = highlight ? .subtle : .ghost
        live.activeHighlight = highlight
    }

    func timeline(_ data: [String: String]) {
        guard let start = Int(data["first"] ?? ""), let last = Int(data["last"] ?? ""),
            let now = Int(data["current"] ?? "")
        else { return }
        guard !scale.isTrackingDrag, last >= start else { return }
        directPlayback = false
        beginTime = start
        endTime = last
        ended = data["ended"] == "1"
        history.stringValue = "可回看 " + duration(last - start)
        if ProcessInfo.processInfo.systemUptime < statusTime { return }
        if followingLive && !paused && !ended {
            // The live thumb represents intent, not the decoder's buffered read position.
            currentTime = last
            scale.doubleValue = 1
        } else {
            let decoded = lastDecoded ?? (awaitingFrame ? currentTime : now)
            let cursor = paused ? currentTime : max(currentTime, decoded)
            currentTime = min(last, max(start, cursor))
            scale.doubleValue = Double(currentTime - start) / Double(max(1, last - start))
        }
        scale.isEnabled = last - start >= 1000
        live.isEnabled = last > start
        live.title = ended ? "到末尾" : "回到直播"
        syncLiveButtonStyle()
        let lag = last - currentTime
        let delayed = !followingLive && lag > 0
        position.stringValue = delayed ? "−" + duration(lag) : (ended ? "已结束" : "直播中")
        position.textColor = delayed || ended ? .secondaryLabelColor : AppPalette.accent
        if paused { position.stringValue = "已暂停" }
        if data["state"] == "closed" { position.stringValue = "已中断" }
        if data["state"] == "end" && ended && lag < 1800 {
            setPauseEnabled(false)
        }
        syncLiveDot()
    }

    var selectedQualityKey: String? {
        let index = quality.indexOfSelectedItem
        return qualityKeys.indices.contains(index) ? qualityKeys[index] : nil
    }

    func updateQuality(_ event: [String: String]) {
        guard let data = event["options"]?.data(using: .utf8),
            let opts = try? JSONDecoder().decode([[String]].self, from: data)
        else { return }
        // Keep the visible rows stable while the user is choosing a tier.
        if quality.panel != nil && !pending && event["busy"] != "1"
            && event["selected"] == selectedQualityKey && (event["loggedIn"] == "1") == qualityLoggedIn
        {
            deferredQuality = event
            return
        }
        deferredQuality = nil
        let lockedList: [String]
        if let rawLocked = event["locked"]?.data(using: .utf8),
            let parsed = try? JSONDecoder().decode([String].self, from: rawLocked)
        {
            lockedList = parsed
        } else {
            lockedList = []
        }
        pending = event["busy"] == "1"
        qualityLocked = Set(lockedList)
        qualityLoggedIn = event["loggedIn"] == "1"
        qualityLogoutIndex = nil
        quality.removeAllItems()
        qualityKeys = []
        var baseNames = [String]()
        for pair in opts where pair.count == 2 {
            let key = pair[0]
            let idx = qualityKeys.count
            qualityKeys.append(key)
            let base = pair[1].components(separatedBy: " · ").first ?? pair[1]
            let unique = baseNames.contains(base) ? base + "（备用）" : base
            baseNames.append(unique)
            if qualityLocked.contains(key) {
                quality.addItem(withTitle: unique + "（登录后解锁）")
                quality.actionIndices.insert(idx)
                quality.dimmedIndices.insert(idx)
            } else {
                quality.addItem(withTitle: unique)
            }
        }
        if qualityLoggedIn && AccountStore.supportedSites.contains(currentSiteCode) && !qualityKeys.isEmpty {
            let logoutIdx = quality.itemTitles.count
            quality.addItem(withTitle: "退出\(platformName)登录")
            quality.actionIndices.insert(logoutIdx)
            quality.dimmedIndices.insert(logoutIdx)
            quality.separatorBeforeIndex = logoutIdx
            qualityLogoutIndex = logoutIdx
        }
        if qualityKeys.isEmpty {
            quality.addItem(withTitle: pending ? "加载中…" : "暂无画质")
        } else if let idx = qualityKeys.firstIndex(of: event["selected"] ?? "") {
            quality.selectItem(at: idx)
        } else if let firstOpen = qualityKeys.indices.first(where: { !qualityLocked.contains(qualityKeys[$0]) }) {
            quality.selectItem(at: firstOpen)
        }
        quality.isEnabled = quality.itemTitles.count > 1 && !pending
        quality.single = quality.itemTitles.count == 1
        syncQualityTooltip()
        setReloadEnabled(!pending)
        syncLiveDot()
    }

    func syncQualityTooltip() {
        syncHeadingTooltip()
        let res = decodedSize.0 > 0 && decodedSize.1 > 0 ? "（当前解码 \(decodedSize.0)×\(decodedSize.1)）" : ""
        if !qualityLocked.isEmpty {
            quality.toolTip = "选择清晰度\(res)，带「登录后解锁」的档位点击后扫码即可开放"
        } else if quality.single {
            quality.toolTip = "平台当前只返回一档画质\(res)"
        } else {
            quality.toolTip = "选择直播间提供的清晰度\(res)"
        }
    }

    func handleQualityAction(_ index: Int) {
        guard !pending else { return }
        if index == qualityLogoutIndex {
            logoutAccount(currentSiteCode)
            return
        }
        guard qualityKeys.indices.contains(index) else { return }
        let key = qualityKeys[index]
        guard qualityLocked.contains(key), AccountStore.supportedSites.contains(currentSiteCode) else { return }
        let rawTitle = quality.itemTitles.indices.contains(index) ? quality.itemTitles[index] : ""
        let cleanTitle = rawTitle.replacingOccurrences(of: "（登录后解锁）", with: "")
        presentLogin(for: currentSiteCode, targetKey: key, targetName: cleanTitle, boundToRoom: true)
    }

    func iconButton(_ b: NSButton, _ image: String, _ title: String, _ action: Selector, size: CGFloat = 28) {
        b.title = ""
        b.isBordered = false
        b.bezelStyle = .regularSquare
        b.imagePosition = .imageOnly
        b.image = NSImage(systemSymbolName: image, accessibilityDescription: title)
        b.symbolConfiguration = .init(pointSize: size >= 28 ? 13 : 12, weight: .medium)
        b.contentTintColor = .labelColor
        b.toolTip = title
        b.setAccessibilityLabel(title)
        b.target = self
        b.action = action
        b.widthAnchor.constraint(equalToConstant: size).isActive = true
        b.heightAnchor.constraint(equalToConstant: size).isActive = true
    }

    func setupStage(_ surface: NSView) {
        let video = decoder.view
        let left = stage
        left.wantsLayer = true
        left.layer?.backgroundColor = NSColor.black.cgColor
        for v in [left, aside] {
            surface.addSubview(v)
            v.translatesAutoresizingMaskIntoConstraints = false
            v.topAnchor.constraint(equalTo: surface.topAnchor).isActive = true
            v.bottomAnchor.constraint(equalTo: surface.bottomAnchor).isActive = true
        }
        asideWidth = aside.widthAnchor.constraint(equalToConstant: Self.sidebarWidth)
        asideWidth.isActive = true
        aside.trailingAnchor.constraint(equalTo: surface.trailingAnchor).isActive = true
        left.leadingAnchor.constraint(equalTo: surface.leadingAnchor).isActive = true
        left.trailingAnchor.constraint(equalTo: aside.leadingAnchor).isActive = true

        welcome.clicked = { [weak self] in
            guard let self else { return }
            if self.immersive {
                self.zoom()
                return
            }
            if self.miniMode { self.setMiniMode(false, announce: false) }
            if self.sideHidden { self.toggleSidebar() }
            if self.entry.stringValue.isEmpty {
                self.window.makeFirstResponder(self.entry)
            } else if !self.pending {
                self.start()
            }
        }
        video.doubleClick = { [weak self] in
            guard let self else { return }
            if self.miniMode { self.setMiniMode(false) } else { self.zoom() }
        }
        video.isHidden = true

        heading.textColor = .white
        heading.maximumNumberOfLines = 1
        heading.usesSingleLineMode = true
        heading.setContentCompressionResistancePriority(.init(490), for: .horizontal)
        heading.setContentHuggingPriority(.init(491), for: .horizontal)
        heading.translatesAutoresizingMaskIntoConstraints = false
        liveDot.translatesAutoresizingMaskIntoConstraints = false
        titlePill.isCapsule = true
        titlePill.contentView.clipsToBounds = true
        titlePill.contentView.addSubview(liveDot)
        titlePill.contentView.addSubview(heading)
        NSLayoutConstraint.activate([
            liveDot.widthAnchor.constraint(equalToConstant: 8),
            liveDot.heightAnchor.constraint(equalToConstant: 8),
            liveDot.leadingAnchor.constraint(equalTo: titlePill.contentView.leadingAnchor, constant: 12),
            liveDot.centerYAnchor.constraint(equalTo: titlePill.contentView.centerYAnchor),
            heading.leadingAnchor.constraint(equalTo: liveDot.trailingAnchor, constant: 8),
            heading.trailingAnchor.constraint(equalTo: titlePill.contentView.trailingAnchor, constant: -13),
            heading.centerYAnchor.constraint(equalTo: titlePill.contentView.centerYAnchor),
            titlePill.heightAnchor.constraint(equalToConstant: 32),
        ])

        iconButton(miniButton, "pip.enter", "小窗模式（⇧⌘P）", #selector(toggleMiniMode), size: 28)
        iconButton(sideButton, "sidebar.right", "收起或展开右侧栏（⌘B）", #selector(toggleSidebar), size: 28)
        windowActionsPill.isCapsule = true
        let actionsRow = row([miniButton, sideButton], 2)
        actionsRow.translatesAutoresizingMaskIntoConstraints = false
        windowActionsPill.contentView.addSubview(actionsRow)
        NSLayoutConstraint.activate([
            actionsRow.leadingAnchor.constraint(equalTo: windowActionsPill.contentView.leadingAnchor, constant: 2),
            actionsRow.trailingAnchor.constraint(
                equalTo: windowActionsPill.contentView.trailingAnchor, constant: -2),
            actionsRow.centerYAnchor.constraint(equalTo: windowActionsPill.contentView.centerYAnchor),
            windowActionsPill.heightAnchor.constraint(equalToConstant: 32),
        ])

        topCluster.passThroughEmptyGaps = true
        titlePill.translatesAutoresizingMaskIntoConstraints = false
        windowActionsPill.translatesAutoresizingMaskIntoConstraints = false
        topCluster.contentView.addSubview(titlePill)
        topCluster.contentView.addSubview(windowActionsPill)
        NSLayoutConstraint.activate([
            titlePill.leadingAnchor.constraint(equalTo: topCluster.contentView.leadingAnchor),
            titlePill.topAnchor.constraint(equalTo: topCluster.contentView.topAnchor),
            titlePill.bottomAnchor.constraint(equalTo: topCluster.contentView.bottomAnchor),
            windowActionsPill.trailingAnchor.constraint(equalTo: topCluster.contentView.trailingAnchor),
            windowActionsPill.topAnchor.constraint(equalTo: topCluster.contentView.topAnchor),
            windowActionsPill.bottomAnchor.constraint(equalTo: topCluster.contentView.bottomAnchor),
            titlePill.trailingAnchor.constraint(
                lessThanOrEqualTo: windowActionsPill.leadingAnchor, constant: -10),
        ])

        live.title = "回到直播"
        live.pillStyle = .ghost
        live.fixedHeight = 24
        live.horizontalPadding = 8
        live.font = .systemFont(ofSize: 12, weight: .medium)
        live.target = self
        live.action = #selector(toLive)
        live.toolTip = "跳到最近的视频关键帧（⌘]）"

        iconButton(reloadButton, "arrow.clockwise", "刷新直播和聊天", #selector(reloadRoom), size: 28)
        reloadButton.toolTip = "重新连接当前房间，保留回看缓存（⌘R）"

        quality.opensAbove = true
        quality.onChange = { [weak self] in self?.pickQuality() }
        quality.onAction = { [weak self] index in self?.handleQualityAction(index) }
        quality.controlSize = .regular
        quality.font = .systemFont(ofSize: 12, weight: .medium)
        quality.toolTip = "从当前直播间提供的清晰度中选择"
        quality.setAccessibilityLabel("清晰度")
        quality.fitsTitle = true
        quality.setContentHuggingPriority(.required, for: .horizontal)
        quality.setContentCompressionResistancePriority(.required, for: .horizontal)
        quality.heightAnchor.constraint(equalToConstant: 26).isActive = true
        quality.cell?.lineBreakMode = .byTruncatingTail

        scale.target = self
        scale.action = #selector(didSeek)
        styleSlider(scale, continuous: false)
        scale.setAccessibilityLabel("回看进度")
        scale.toolTip = "向左拖动回看，放开后从最近的关键帧开始"
        position.font = .monospacedDigitSystemFont(ofSize: 11, weight: .medium)
        history.font = .monospacedDigitSystemFont(ofSize: 11, weight: .regular)

        iconButton(pauseButton, "pause.fill", "暂停或恢复（空格）", #selector(togglePause), size: 28)
        iconButton(muteButton, "speaker.wave.2.fill", "静音或恢复声音（M）", #selector(toggleMute), size: 28)
        iconButton(
            zoomButton, "arrow.up.left.and.arrow.down.right", "视频全屏（双击画面或 ⌃⌘F，Esc 退出）",
            #selector(zoom), size: 28)
        volume.target = self
        volume.action = #selector(volumeChanged)
        styleSlider(volume)
        volume.toolTip = "播放器音量"
        volume.setAccessibilityLabel("播放器音量")
        volume.widthAnchor.constraint(equalToConstant: 80).isActive = true

        let transport = row([pauseButton, reloadButton, live, position, stretch(NSView()), history], 6)
        iconButton(danmakuButton, "captions.bubble.fill", "关闭弹幕（⇧⌘D）", #selector(toggleDanmaku), size: 28)
        iconButton(danmakuSettingsButton, "slider.horizontal.3", "弹幕设置", #selector(showDanmakuSettings), size: 28)
        let optDivider = hairline(color: NSColor.white.withAlphaComponent(0.14), vertical: true, length: 14)
        let options = row(
            [danmakuButton, danmakuSettingsButton, optDivider, quality, muteButton, volume, zoomButton], 6)

        for group in [transport, options] {
            buttons.addSubview(group)
            group.translatesAutoresizingMaskIntoConstraints = false
            group.heightAnchor.constraint(equalToConstant: 30).isActive = true
        }
        NSLayoutConstraint.activate([
            transport.leadingAnchor.constraint(equalTo: buttons.leadingAnchor),
            transport.topAnchor.constraint(equalTo: buttons.topAnchor),
            options.trailingAnchor.constraint(equalTo: buttons.trailingAnchor),
            options.bottomAnchor.constraint(equalTo: buttons.bottomAnchor),
        ])
        wideBar = [
            options.topAnchor.constraint(equalTo: transport.topAnchor),
            transport.trailingAnchor.constraint(equalTo: options.leadingAnchor, constant: -14),
        ]
        narrowBar = [
            options.topAnchor.constraint(equalTo: transport.bottomAnchor, constant: 2),
            transport.trailingAnchor.constraint(equalTo: buttons.trailingAnchor),
        ]
        fitPlaybackBar()

        scale.translatesAutoresizingMaskIntoConstraints = false
        buttons.translatesAutoresizingMaskIntoConstraints = false
        lowerDock.contentView.addSubview(scale)
        lowerDock.contentView.addSubview(buttons)
        NSLayoutConstraint.activate([
            scale.topAnchor.constraint(equalTo: lowerDock.contentView.topAnchor, constant: 9),
            scale.leadingAnchor.constraint(equalTo: lowerDock.contentView.leadingAnchor, constant: 14),
            scale.trailingAnchor.constraint(equalTo: lowerDock.contentView.trailingAnchor, constant: -14),
            buttons.topAnchor.constraint(equalTo: scale.bottomAnchor, constant: 5),
            buttons.leadingAnchor.constraint(equalTo: lowerDock.contentView.leadingAnchor, constant: 12),
            buttons.trailingAnchor.constraint(equalTo: lowerDock.contentView.trailingAnchor, constant: -12),
            buttons.bottomAnchor.constraint(equalTo: lowerDock.contentView.bottomAnchor, constant: -8),
        ])

        iconButton(miniPauseButton, "pause.fill", "暂停或恢复（空格）", #selector(togglePause), size: 26)
        iconButton(miniReloadButton, "arrow.clockwise", "刷新直播和聊天（⌘R）", #selector(reloadRoom), size: 26)
        iconButton(miniDanmakuButton, "captions.bubble.fill", "关闭弹幕（⇧⌘D）", #selector(toggleDanmaku), size: 26)
        iconButton(miniMuteButton, "speaker.wave.2.fill", "静音或恢复声音（M）", #selector(toggleMute), size: 26)
        setPauseEnabled(false)
        miniVolume.target = self
        miniVolume.action = #selector(miniVolumeChanged)
        styleSlider(miniVolume)
        miniVolume.toolTip = "播放器音量"
        miniVolume.setAccessibilityLabel("小窗音量")
        miniVolume.widthAnchor.constraint(equalToConstant: 56).isActive = true

        let miniDivider = hairline(color: NSColor.white.withAlphaComponent(0.14), vertical: true, length: 12)

        miniDock.isCapsule = true
        let miniRow = row(
            [miniPauseButton, miniReloadButton, miniDanmakuButton, miniDivider, miniMuteButton, miniVolume], 5)
        miniRow.translatesAutoresizingMaskIntoConstraints = false
        miniDock.contentView.addSubview(miniRow)
        NSLayoutConstraint.activate([
            miniRow.leadingAnchor.constraint(equalTo: miniDock.contentView.leadingAnchor, constant: 10),
            miniRow.trailingAnchor.constraint(equalTo: miniDock.contentView.trailingAnchor, constant: -12),
            miniRow.centerYAnchor.constraint(equalTo: miniDock.contentView.centerYAnchor),
            miniDock.heightAnchor.constraint(equalToConstant: 36),
        ])

        let container = NSView()
        for v in [container, danmaku, upperShade, lowerShade, topCluster, lowerDock, miniDock] {
            left.addSubview(v)
            v.translatesAutoresizingMaskIntoConstraints = false
        }
        container.pinToEdges(video)
        container.pinToEdges(welcome)

        left.addSubview(stageToast)
        stageToast.translatesAutoresizingMaskIntoConstraints = false
        headerLeading = topCluster.leadingAnchor.constraint(equalTo: left.leadingAnchor, constant: 82)
        headerTop = topCluster.topAnchor.constraint(equalTo: left.topAnchor, constant: 8)
        upperShadeHeight = upperShade.heightAnchor.constraint(equalToConstant: 82)
        lowerShadeHeight = lowerShade.heightAnchor.constraint(equalToConstant: 132)
        NSLayoutConstraint.activate([
            container.topAnchor.constraint(equalTo: left.topAnchor),
            container.bottomAnchor.constraint(equalTo: left.bottomAnchor),
            container.leadingAnchor.constraint(equalTo: left.leadingAnchor),
            container.trailingAnchor.constraint(equalTo: left.trailingAnchor),
            danmaku.topAnchor.constraint(equalTo: left.topAnchor),
            danmaku.bottomAnchor.constraint(equalTo: left.bottomAnchor),
            danmaku.leadingAnchor.constraint(equalTo: left.leadingAnchor),
            danmaku.trailingAnchor.constraint(equalTo: left.trailingAnchor),
            upperShade.topAnchor.constraint(equalTo: left.topAnchor),
            upperShade.leadingAnchor.constraint(equalTo: left.leadingAnchor),
            upperShade.trailingAnchor.constraint(equalTo: left.trailingAnchor),
            upperShadeHeight,
            lowerShade.bottomAnchor.constraint(equalTo: left.bottomAnchor),
            lowerShade.leadingAnchor.constraint(equalTo: left.leadingAnchor),
            lowerShade.trailingAnchor.constraint(equalTo: left.trailingAnchor),
            lowerShadeHeight,
            headerLeading,
            headerTop,
            topCluster.trailingAnchor.constraint(equalTo: left.trailingAnchor, constant: -14),
            lowerDock.leadingAnchor.constraint(equalTo: left.leadingAnchor, constant: 14),
            lowerDock.trailingAnchor.constraint(equalTo: left.trailingAnchor, constant: -14),
            lowerDock.bottomAnchor.constraint(equalTo: left.bottomAnchor, constant: -12),
            miniDock.centerXAnchor.constraint(equalTo: left.centerXAnchor),
            miniDock.bottomAnchor.constraint(equalTo: left.bottomAnchor, constant: -10),
            miniDock.widthAnchor.constraint(lessThanOrEqualTo: left.widthAnchor, constant: -24),
            stageToast.centerXAnchor.constraint(equalTo: left.centerXAnchor),
            stageToast.topAnchor.constraint(equalTo: topCluster.bottomAnchor, constant: 10),
            stageToast.widthAnchor.constraint(lessThanOrEqualTo: left.widthAnchor, constant: -36),
        ])

        controls = [topCluster, lowerDock]
        resetControls()
        loadAudioPrefs()
        loadMiniFramePref()
        syncHeaderInsets()
        for v in [topCluster, lowerDock, miniDock, upperShade, lowerShade] {
            v.isHidden = true
            v.alphaValue = 0
        }

        window.acceptsMouseMovedEvents = true
        motionMonitor = NSEvent.addLocalMonitorForEvents(matching: [
            .mouseMoved, .leftMouseDragged, .leftMouseUp, .leftMouseDown, .rightMouseDown, .otherMouseDown,
            .scrollWheel,
        ]) { [weak self] event in
            guard let self else { return event }
            let matchesWindow =
                event.window === self.window
                || (self.immersive && event.type == .mouseMoved && event.window == nil
                    && self.window.isKeyWindow && NSApp.isActive)
            if matchesWindow {
                if self.immersive {
                    let point =
                        event.window === self.window
                        ? event.locationInWindow
                        : self.window.mouseLocationOutsideOfEventStream
                    if self.isPointInStage(point) {
                        self.revealControls()
                    } else {
                        self.hideFullscreenHudOutsideStage()
                    }
                } else if event.type == .leftMouseUp {
                    DispatchQueue.main.async { [weak self] in self?.syncWindowControls() }
                } else {
                    self.showWindowControls(self.isPointInStage(event.locationInWindow))
                }
            }
            return event
        }
        stage.pointerChanged = { [weak self] inside in
            guard let self else { return }
            if self.immersive {
                guard !inside else { return }
                if !self.isPointInStage(self.window.mouseLocationOutsideOfEventStream) {
                    self.hideFullscreenHudOutsideStage()
                }
            } else {
                self.showWindowControls(inside)
            }
        }
        stage.pointerMoved = { [weak self] in
            guard let self else { return }
            if self.immersive {
                self.revealControls()
            } else {
                self.showWindowControls(true)
            }
        }
        quality.didDismiss = { [weak self] in
            guard let self else { return }
            if let event = self.deferredQuality {
                self.deferredQuality = nil
                if !self.pending && event["selected"] == self.selectedQualityKey {
                    self.updateQuality(event)
                }
            }
            self.syncWindowControls()
        }
        showWindowControls(false)
        localKeys = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self, event.window === self.window else { return event }
            if self.quality.panel != nil || self.sitePicker.panel != nil || self.danmakuPopover.isShown
                || self.window.attachedSheet != nil
            {
                return event
            }
            if event.charactersIgnoringModifiers?.lowercased() == "l",
                event.modifierFlags.intersection([.command, .option, .control, .shift]) == .command
            {
                self.focusLink()
                return nil
            }
            if event.keyCode == 53 {
                if self.immersive {
                    self.zoom()
                    return nil
                }
                if self.miniMode {
                    self.setMiniMode(false)
                    return nil
                }
            }
            if self.window.firstResponder is NSTextView { return event }
            let mods = event.modifierFlags.intersection([.command, .control, .option])
            guard mods.isEmpty else { return event }
            switch event.keyCode {
            case 49:
                self.performTogglePause(announce: true)
                return nil
            case 123:
                self.stepSeek(-10_000)
                return nil
            case 124:
                self.stepSeek(10_000)
                return nil
            case 126:
                self.stepVolume(5)
                return nil
            case 125:
                self.stepVolume(-5)
                return nil
            default:
                if event.charactersIgnoringModifiers?.lowercased() == "m" {
                    self.performToggleMute(announce: true)
                    return nil
                }
                return event
            }
        }
    }

    func syncHeaderInsets() {
        guard headerLeading != nil, headerTop != nil else { return }
        if immersive {
            headerLeading.constant = 16
            headerTop.constant = 14
            return
        }
        let lights = trafficLightButtons()
        let lightsRight = lights.map { $0.convert($0.bounds, to: nil).maxX }.max() ?? 68
        headerLeading.constant = max(78, ceil(lightsRight) + 12)
        if let closeBtn = lights.first, let winHeight = window?.frame.height, winHeight > 0 {
            let rect = closeBtn.convert(closeBtn.bounds, to: nil)
            let fromTop = winHeight - rect.midY
            headerTop.constant = max(6, min(14, round(fromTop - 16)))
        } else {
            headerTop.constant = 8
        }
    }

    @objc func pasteLink() {
        guard let text = NSPasteboard.general.string(forType: .string), !text.isEmpty else { return }
        entry.stringValue = String(text.prefix(3000))
        entryChanged(Notification(name: NSControl.textDidChangeNotification))
        window.makeFirstResponder(entry)
    }

    func fitPlaybackBar() {
        guard let surface = window?.contentView, !wideBar.isEmpty else { return }
        let compact = surface.bounds.width - (sideHidden ? 0 : Self.sidebarWidth) < 666
        let next = compact ? narrowBar : wideBar
        guard !next[0].isActive else { return }
        NSLayoutConstraint.deactivate(compact ? wideBar : narrowBar)
        NSLayoutConstraint.activate(next)
    }

    func isPointInStage(_ windowPoint: NSPoint) -> Bool {
        stage.bounds.contains(stage.convert(windowPoint, from: nil))
    }

    func clearIdleTimer() {
        idleTimer?.invalidate()
        idleTimer = nil
    }

    func trafficLightButtons() -> [NSButton] {
        [.closeButton, .miniaturizeButton, .zoomButton].compactMap { window?.standardWindowButton($0) }
    }

    func setTrafficLightsVisible(_ visible: Bool) {
        let buttons = trafficLightButtons()
        let targetAlpha: CGFloat = visible ? 1 : 0
        guard
            buttons.contains(where: { $0.isHidden == visible || abs($0.alphaValue - targetAlpha) >= 0.01 })
        else { return }
        if visible {
            for button in buttons { button.isHidden = false }
            GlassMotion.animate(GlassMotion.hudShow, timing: GlassMotion.easeOut) {
                for button in buttons { button.animator().alphaValue = 1 }
            }
        } else {
            let gen = hudGeneration
            GlassMotion.animate(
                GlassMotion.hudHide, timing: GlassMotion.easeIn,
                {
                    for button in buttons { button.animator().alphaValue = 0 }
                },
                completion: { [weak self] in
                    guard let self, self.miniMode, self.hudGeneration == gen, !self.hudVisible else { return }
                    for button in self.trafficLightButtons() { button.isHidden = true }
                })
        }
    }

    func setHudVisible(_ visible: Bool, completion: (() -> Void)? = nil) {
        let hudViews = controls + [upperShade, lowerShade]
        let stateDiffers = hudVisible != visible
        let visibilityDiffers = hudViews.contains { $0.isHidden == visible }
        guard stateDiffers || visibilityDiffers else {
            if miniMode { setTrafficLightsVisible(visible) }
            completion?()
            return
        }
        hudVisible = visible
        hudGeneration += 1
        let gen = hudGeneration
        if miniMode { setTrafficLightsVisible(visible) }

        if visible {
            let activeBottom = miniMode ? miniDock : lowerDock
            for v in hudViews {
                v.layer?.removeAllAnimations()
                v.isHidden = false
            }
            if activeBottom.alphaValue < 0.05 {
                GlassMotion.springSlideIn(activeBottom.layer, offsetY: -6)
            }
            if topCluster.alphaValue < 0.05 {
                GlassMotion.springSlideIn(topCluster.layer, offsetY: 5)
            }
            GlassMotion.animate(
                GlassMotion.hudShow, timing: GlassMotion.easeOut,
                {
                    for v in hudViews { v.animator().alphaValue = 1 }
                }, completion: completion)
        } else {
            GlassMotion.animate(
                GlassMotion.hudHide, timing: GlassMotion.easeIn,
                {
                    for v in hudViews { v.animator().alphaValue = 0 }
                },
                completion: { [weak self] in
                    guard let self, self.hudGeneration == gen, !self.hudVisible else { return }
                    for v in hudViews { v.isHidden = true }
                    completion?()
                })
        }
    }

    func showWindowControls(_ inside: Bool) {
        guard !immersive else { return }
        let visible = inside || quality.panel != nil || scale.isTrackingDrag || danmakuPopover.isShown
        setHudVisible(visible)
    }

    func syncWindowControls() {
        guard !immersive, let window else { return }
        showWindowControls(isPointInStage(window.mouseLocationOutsideOfEventStream))
    }

    func windowDidResize(_ note: Notification) {
        if miniMode { saveMiniFramePref(window.frame) }
        syncHeaderInsets()
        fitPlaybackBar()
        syncWindowControls()
        restoreChatPosition()
    }

    func windowDidMove(_ note: Notification) {
        if miniMode { saveMiniFramePref(window.frame) }
        syncWindowControls()
    }
    func windowDidDeminiaturize(_ note: Notification) { syncWindowControls() }

    func setSidebar(hidden: Bool) {
        guard hidden != sideHidden else { return }
        if hidden {
            preserveChatReading()
            listPopover.close()
            sitePicker.dismiss()
            window.makeFirstResponder(nil)
        }
        sideHidden = hidden
        sidebarGeneration += 1
        let gen = sidebarGeneration
        if !hidden { aside.isHidden = false }
        fitPlaybackBar()
        let targetWidth: CGFloat = hidden ? 0 : Self.sidebarWidth
        if GlassMotion.prefersInstant {
            asideWidth.constant = targetWidth
            aside.alphaValue = hidden ? 0 : 1
            aside.isHidden = hidden
            window.contentView?.layoutSubtreeIfNeeded()
            syncWindowControls()
            if !hidden { restoreChatPosition() }
        } else {
            GlassMotion.animate(
                GlassMotion.normal, timing: GlassMotion.easeOut,
                {
                    asideWidth.animator().constant = targetWidth
                    aside.animator().alphaValue = hidden ? 0 : 1
                    window.contentView?.layoutSubtreeIfNeeded()
                },
                completion: { [weak self] in
                    guard let self, self.sidebarGeneration == gen else { return }
                    if self.sideHidden { self.aside.isHidden = true }
                    self.syncWindowControls()
                    if !self.sideHidden { self.restoreChatPosition() }
                })
        }
        sideButton.toolTip = hidden ? "展开右侧栏（⌘B）" : "收起右侧栏（⌘B）"
        sideButton.contentTintColor = hidden ? AppPalette.accent : .labelColor
        sideButton.activeFill = hidden
    }

    @objc func toggleSidebar() {
        if miniMode {
            setMiniMode(false, announce: false)
            setSidebar(hidden: false)
            return
        }
        setSidebar(hidden: !sideHidden)
        if immersive { revealControls() }
    }

    func hidePointer() {
        guard !idleCursorHidden else { return }
        NSCursor.hide()
        idleCursorHidden = true
    }

    func restorePointer() {
        guard idleCursorHidden else { return }
        NSCursor.unhide()
        idleCursorHidden = false
    }

    func windowDidResignKey(_ note: Notification) {
        restorePointer()
        clearIdleTimer()
    }

    func applicationWillResignActive(_ note: Notification) {
        restorePointer()
        clearIdleTimer()
    }

    func windowDidBecomeKey(_ note: Notification) {
        if immersive { revealControls() } else { syncWindowControls() }
    }

    func revealControls() {
        guard immersive else { return }
        restorePointer()
        setHudVisible(true)
        // Reuse a single timer even on high-frequency mouse movement.
        if let timer = idleTimer, timer.isValid {
            timer.fireDate = Date(timeIntervalSinceNow: 2.5)
        } else {
            idleTimer = Timer.scheduledTimer(withTimeInterval: 2.5, repeats: false) { [weak self] _ in
                guard let self else { return }
                self.idleTimer = nil
                self.hideIdleControls(at: self.window.mouseLocationOutsideOfEventStream)
            }
        }
    }

    func syncHeading() {
        let shown = miniMode && !authorName.isEmpty ? authorName : roomHeading
        heading.stringValue = shown
        syncHeadingTooltip()
        heading.invalidateIntrinsicContentSize()
    }

    private func syncHeadingTooltip() {
        var details = roomHeading == AppIdentity.name ? [] : [roomHeading]
        if decodedSize.0 > 0 && decodedSize.1 > 0 {
            details.append("当前解码 \(decodedSize.0)×\(decodedSize.1)")
        }
        heading.toolTip = details.isEmpty ? nil : details.joined(separator: "\n")
        heading.setAccessibilityHelp(heading.toolTip)
    }

    func hideFullscreenHudOutsideStage() {
        guard immersive, quality.panel == nil, scale.isTrackingDrag == false, !danmakuPopover.isShown else {
            return
        }
        clearIdleTimer()
        restorePointer()
        setHudVisible(false)
    }

    func hideIdleControls(at point: NSPoint) {
        guard immersive else { return }
        let activeBottom = miniMode ? miniDock : lowerDock
        let inHudPill = [titlePill, windowActionsPill, activeBottom].contains {
            !$0.isHidden && $0.bounds.contains($0.convert(point, from: nil))
        }
        if quality.panel != nil || sitePicker.panel != nil || inHudPill
            || scale.isTrackingDrag || NSEvent.pressedMouseButtons != 0
            || window.attachedSheet != nil || danmakuPopover.isShown
        {
            revealControls()
            return
        }
        // Keep the pointer available in the sidebar, popovers and other windows.
        let shouldHideCursor =
            isPointInStage(point) && window.isKeyWindow && NSApp.isActive && !listPopover.isShown
        setHudVisible(false) { [weak self] in
            guard let self, self.immersive, !self.hudVisible, shouldHideCursor else { return }
            if self.window.isKeyWindow, NSApp.isActive, !self.listPopover.isShown {
                self.hidePointer()
            }
        }
    }

    func showToast(_ text: String, error: Bool = false, loading: Bool = false) {
        guard !text.isEmpty else { return }
        toastTimer?.invalidate()
        toastGeneration += 1
        toastIsLoading = loading
        stageToast.configure(text, error: error, loading: loading)
        let wasHidden = stageToast.isHidden || stageToast.alphaValue < 0.05
        stageToast.isHidden = false
        stage.layoutSubtreeIfNeeded()
        if wasHidden {
            GlassMotion.springSlideIn(stageToast.layer, offsetY: 6, stiffness: 360, damping: 24)
        }
        GlassMotion.animate(GlassMotion.quick, timing: GlassMotion.easeOut) {
            stageToast.animator().alphaValue = 1
        }
        let duration: TimeInterval = loading ? 8.0 : (error ? 3.8 : 2.2)
        toastTimer = Timer.scheduledTimer(withTimeInterval: duration, repeats: false) { [weak self] _ in
            self?.hideToast()
        }
    }

    func hideToast() {
        toastTimer?.invalidate()
        toastTimer = nil
        toastIsLoading = false
        guard !stageToast.isHidden else { return }
        toastGeneration += 1
        let gen = toastGeneration
        GlassMotion.animate(
            0.18, timing: GlassMotion.easeIn,
            {
                stageToast.animator().alphaValue = 0
            },
            completion: { [weak self] in
                guard let self, self.toastGeneration == gen else { return }
                self.stageToast.isHidden = true
            })
    }

    func loadAudioPrefs() {
        #if !QA
            let defaults = UserDefaults.standard
            if defaults.object(forKey: "playerRememberedVolume") != nil {
                let savedRemembered = defaults.integer(forKey: "playerRememberedVolume")
                rememberedVolume = min(100, max(1, savedRemembered))
            }
            if defaults.object(forKey: "playerVolume") != nil {
                let savedVolume = min(100, max(0, defaults.integer(forKey: "playerVolume")))
                volume.integerValue = savedVolume
            }
            muted = defaults.bool(forKey: "playerMuted") || volume.integerValue == 0
            if muted { volume.integerValue = 0 }
            decoder.sound(volume.integerValue, muted)
            syncButtons()
        #endif
    }

    func saveAudioPrefs() {
        #if !QA
            let defaults = UserDefaults.standard
            defaults.set(volume.integerValue, forKey: "playerVolume")
            defaults.set(muted, forKey: "playerMuted")
            defaults.set(rememberedVolume, forKey: "playerRememberedVolume")
        #endif
    }

    func loadMiniFramePref() {
        #if !QA
            guard let raw = UserDefaults.standard.string(forKey: "miniWindowFrame") else { return }
            let rect = NSRectFromString(raw)
            if rect.width >= Self.miniMinSize.width && rect.height >= Self.miniMinSize.height {
                savedMiniFrame = rect
            }
        #endif
    }

    func saveMiniFramePref(_ frame: NSRect) {
        guard frame.width >= Self.miniMinSize.width && frame.height >= Self.miniMinSize.height else { return }
        savedMiniFrame = frame
        #if !QA
            UserDefaults.standard.set(NSStringFromRect(frame), forKey: "miniWindowFrame")
        #endif
    }

    func resolvedMiniFrame() -> NSRect {
        let screens = NSScreen.screens.map(\.visibleFrame)
        let fallbackScreen =
            (window.screen ?? NSScreen.main)?.visibleFrame
            ?? NSRect(x: 0, y: 0, width: 1200, height: 800)
        if savedMiniFrame.width >= Self.miniMinSize.width && savedMiniFrame.height >= Self.miniMinSize.height {
            let targetScreen =
                screens.filter { $0.intersects(savedMiniFrame) }.max {
                    let a = $0.intersection(savedMiniFrame)
                    let b = $1.intersection(savedMiniFrame)
                    return a.width * a.height < b.width * b.height
                } ?? fallbackScreen
            let w = min(savedMiniFrame.width, targetScreen.width - 24)
            let h = min(savedMiniFrame.height, targetScreen.height - 24)
            let x = min(max(savedMiniFrame.origin.x, targetScreen.minX + 8), targetScreen.maxX - w - 8)
            let y = min(max(savedMiniFrame.origin.y, targetScreen.minY + 8), targetScreen.maxY - h - 8)
            return NSRect(x: round(x), y: round(y), width: round(w), height: round(h))
        }
        let w: CGFloat = min(560, fallbackScreen.width - 48)
        let h: CGFloat = round(w * 9.0 / 16.0)
        return NSRect(
            x: round(fallbackScreen.maxX - w - 24),
            y: round(fallbackScreen.maxY - h - 24),
            width: w, height: h)
    }

    // A removed display can leave a saved frame with no reachable title bar.
    static func visibleNormalFrame(_ frame: NSRect, screens: [NSRect]) -> NSRect {
        guard let screen = screens.first else { return frame }
        let title = NSRect(x: frame.minX, y: frame.maxY - 32, width: frame.width, height: 32)
        if screens.contains(where: { $0.intersection(title).width >= 120 && $0.intersection(title).height >= 16 }) {
            return frame
        }
        let w = max(normalMinSize.width, min(frame.width, screen.width))
        let h = max(normalMinSize.height, min(frame.height, screen.height))
        return NSRect(x: round(screen.midX - w / 2), y: round(screen.maxY - h), width: w, height: h)
    }

    func stepSeek(_ deltaMs: Int) {
        guard activeMedia || awaitingFrame else { return }
        guard scale.isEnabled, endTime > beginTime else {
            showToast("当前视频暂不支持回看")
            return
        }
        if deltaMs > 0 && followingLive {
            showToast("已在最新直播")
            return
        }
        let base = followingLive ? endTime : currentTime
        let seconds = abs(deltaMs) / 1000
        if deltaMs < 0 {
            if base <= beginTime + 400 {
                showToast("已在最早可回看位置")
                return
            }
            let target = max(beginTime, base + deltaMs)
            moveTo(target)
            showToast("快退 \(seconds) 秒  −" + duration(max(0, endTime - target)))
        } else {
            let target = base + deltaMs
            if target >= endTime - 1500 {
                moveTo(-1)
                showToast("已回到最新直播")
            } else {
                moveTo(target)
                showToast("快进 \(seconds) 秒  −" + duration(max(0, endTime - target)))
            }
        }
    }

    func stepVolume(_ delta: Int) {
        let base = muted ? 0 : volume.integerValue
        let next = min(100, max(0, base + delta))
        volume.integerValue = next
        volumeChanged()
        showToast(muted || next == 0 ? "已静音" : "音量 \(next)%")
    }

    @objc func toggleMiniMode() {
        setMiniMode(!miniMode)
    }

    func setMiniMode(_ enabled: Bool, announce: Bool = true, animateFrame: Bool = true) {
        guard miniMode != enabled else { return }
        if enabled && immersive {
            if announce { showToast("请先退出全屏再进入小窗模式") }
            return
        }
        danmakuPopover.close()
        miniMode = enabled
        if enabled {
            preserveChatReading()
            preMiniFrame = window.frame
            preMiniSidebarHidden = sideHidden
            window.setFrameAutosaveName("")
            listPopover.close()
            quality.dismiss()
            sitePicker.dismiss()
            // Collapse sidebar synchronously before resizing so asideWidth does not fight mini frame sizing.
            sideHidden = true
            sidebarGeneration += 1
            asideWidth.constant = 0
            aside.alphaValue = 0
            aside.isHidden = true
            sideButton.isHidden = true
            lowerDock.isHidden = true
            lowerDock.alphaValue = 0
            controls = [topCluster, miniDock]
            upperShadeHeight.constant = 52
            lowerShadeHeight.constant = 64
            if hudVisible {
                miniDock.isHidden = false
                miniDock.alphaValue = 1
            }
            window.contentMinSize = Self.miniMinSize
            window.isMovableByWindowBackground = true
            window.level = .floating
            let rect = resolvedMiniFrame()
            window.setFrame(rect, display: true, animate: animateFrame && !GlassMotion.prefersInstant)
            saveMiniFramePref(window.frame)
            syncHeading()
            syncHeaderInsets()
            syncButtons()
            syncDanmakuButtons()
            miniButton.image = NSImage(systemSymbolName: "pip.exit", accessibilityDescription: "退出小窗模式")
            miniButton.contentTintColor = AppPalette.accent
            miniButton.toolTip = "退出小窗模式（Esc 或 ⇧⌘P）"
            miniMenuItem?.title = "退出小窗模式"
            if announce { showToast("已进入小窗模式（双击或按 Esc 退出）") }
        } else {
            saveMiniFramePref(window.frame)
            miniDock.isHidden = true
            miniDock.alphaValue = 0
            controls = [topCluster, lowerDock]
            upperShadeHeight.constant = 82
            lowerShadeHeight.constant = 132
            if hudVisible {
                lowerDock.isHidden = false
                lowerDock.alphaValue = 1
            }
            window.isMovableByWindowBackground = false
            window.level = windowPinned ? .floating : .normal
            window.contentMinSize = Self.normalMinSize
            window.setFrameAutosaveName(Self.windowAutosaveName)
            if preMiniFrame.width >= Self.normalMinSize.width && preMiniFrame.height >= Self.normalMinSize.height {
                let frame = Self.visibleNormalFrame(preMiniFrame, screens: NSScreen.screens.map(\.visibleFrame))
                window.setFrame(frame, display: true, animate: animateFrame && !GlassMotion.prefersInstant)
            }
            syncHeading()
            syncHeaderInsets()
            for button in trafficLightButtons() {
                button.isHidden = false
                button.alphaValue = 1
            }
            sideButton.isHidden = false
            setSidebar(hidden: preMiniSidebarHidden)
            miniButton.image = NSImage(systemSymbolName: "pip.enter", accessibilityDescription: "小窗模式")
            miniButton.contentTintColor = .labelColor
            miniButton.toolTip = "小窗模式（⇧⌘P）"
            miniMenuItem?.title = "小窗模式"
            if announce { showToast("已退出小窗模式") }
        }
        fitPlaybackBar()
        window.contentView?.layoutSubtreeIfNeeded()
        syncWindowControls()
    }

    func setImmersive(_ enabled: Bool) {
        if enabled && miniMode { setMiniMode(false, announce: false) }
        guard immersive != enabled else { return }
        immersive = enabled
        if enabled { previousSidebarHidden = sideHidden }
        setSidebar(hidden: enabled || previousSidebarHidden)
        syncHeaderInsets()
        clearIdleTimer()
        if enabled {
            revealControls()
        } else {
            restorePointer()
            window.level = windowPinned ? .floating : .normal
            syncWindowControls()
        }
        zoomButton.image = NSImage(
            systemSymbolName: enabled ? "arrow.down.right.and.arrow.up.left" : "arrow.up.left.and.arrow.down.right",
            accessibilityDescription: enabled ? "退出全屏" : "进入全屏")
        window.contentView?.layoutSubtreeIfNeeded()
        if !enabled { restoreChatPosition() }
    }

    func windowWillEnterFullScreen(_ notification: Notification) { setImmersive(true) }
    func windowDidEnterFullScreen(_ notification: Notification) {
        guard immersive else { return }
        if isPointInStage(window.mouseLocationOutsideOfEventStream) { revealControls() }
    }
    func windowWillExitFullScreen(_ notification: Notification) { setImmersive(false) }
    func windowDidExitFullScreen(_ notification: Notification) { restoreChatPosition() }
    func windowDidFailToEnterFullScreen(_ window: NSWindow) {
        setImmersive(false)
        if !miniMode { window.level = windowPinned ? .floating : .normal }
    }
    func windowDidFailToExitFullScreen(_ window: NSWindow) { setImmersive(true) }
    @objc func zoom() {
        if !immersive {
            if miniMode { setMiniMode(false, announce: false, animateFrame: false) }
            if window.level != .normal { window.level = .normal }
        }
        window.toggleFullScreen(nil)
    }
    @objc func togglePause() { performTogglePause(announce: false) }

    func performTogglePause(announce: Bool) {
        guard pauseButton.isEnabled else { return }
        paused.toggle()
        if directPlayback {
            position.stringValue = paused ? "已暂停" : "直播中"
        } else if paused && followingLive {
            currentTime = max(beginTime, min(endTime, lastDecoded ?? endTime))
            followingLive = false
        }
        decoder.pause(paused)
        danmaku.setPaused(paused)
        syncButtons()
        syncLiveButtonStyle()
        syncLiveDot()
        if announce { showToast(paused ? "已暂停" : "继续播放") }
    }

    @objc func toggleMute() { performToggleMute(announce: false) }

    func performToggleMute(announce: Bool) {
        if muted || volume.integerValue == 0 {
            volume.integerValue = rememberedVolume
        } else {
            rememberedVolume = volume.integerValue
            volume.integerValue = 0
        }
        volumeChanged()
        if announce { showToast(muted ? "已静音" : "取消静音（\(volume.integerValue)%）") }
    }

    @objc func miniVolumeChanged() {
        volume.integerValue = miniVolume.integerValue
        volumeChanged()
    }

    @objc func volumeChanged() {
        muted = volume.integerValue == 0
        if !muted { rememberedVolume = volume.integerValue }
        if miniVolume.integerValue != volume.integerValue { miniVolume.integerValue = volume.integerValue }
        decoder.sound(volume.integerValue, muted)
        syncButtons()
        saveAudioPrefs()
    }

    func syncButtons() {
        let pauseImg = NSImage(
            systemSymbolName: paused ? "play.fill" : "pause.fill", accessibilityDescription: paused ? "继续" : "暂停")
        let muteImg = NSImage(
            systemSymbolName: muted || volume.integerValue == 0 ? "speaker.slash.fill" : "speaker.wave.2.fill",
            accessibilityDescription: "音量")
        let muteTip = muted ? "取消静音（M）" : "静音（M）"
        for btn in [pauseButton, miniPauseButton] { btn.image = pauseImg }
        miniPauseButton.isEnabled = pauseButton.isEnabled
        miniReloadButton.isEnabled = reloadButton.isEnabled
        for btn in [muteButton, miniMuteButton] {
            btn.image = muteImg
            btn.toolTip = muteTip
        }
        if miniVolume.integerValue != volume.integerValue { miniVolume.integerValue = volume.integerValue }
    }

    func receiveMedia(_ event: [String: String]) {
        guard let dir = mediaPath, let name = event["name"],
            name.range(of: "^[0-9a-f]{24}$", options: .regularExpression) != nil
        else { return }
        let file = dir.appendingPathComponent(name).path
        let descriptor = Darwin.open(file, O_RDONLY | O_NONBLOCK | O_CLOEXEC)
        guard descriptor >= 0 else {
            notice("无法打开本地视频流，请刷新。", error: true)
            return
        }
        _ = fcntl(descriptor, F_SETFL, 0)
        unlink(file)
        followingLive = event["archive"] != "1"
        danmaku.setPaused(false)
        danmaku.setReplayHidden(!followingLive)
        decodedSize = (0, 0)
        syncQualityTooltip()
        mediaOffset = Int(event["offset"] ?? "0") ?? 0
        if followingLive { scale.doubleValue = 1 } else { currentTime = mediaOffset }
        mediaID = UUID()
        let rev = mediaID
        lastDecoded = nil
        paused = false
        activeMedia = false
        awaitingFrame = true
        setPauseEnabled(false)
        syncButtons()
        syncLiveButtonStyle()
        syncLiveDot()
        if !welcome.isHidden { notice("正在缓冲画面…") }
        decoder.view.isHidden = false
        welcome.isHidden = true
        decoder.sound(volume.integerValue, muted)
        decoder.start(descriptor, live: followingLive) { [weak self] ok in
            guard let self, self.mediaID == rev else { return }
            self.activeMedia = ok
            self.awaitingFrame = ok
            self.recovery.begin(pipe: name, sourceTime: self.endTime, now: ProcessInfo.processInfo.systemUptime)
            self.syncLiveDot()
            if !ok { self.notice("播放引擎启动失败，请刷新。", error: true) }
        }
    }

    func pollDecoder() {
        guard activeMedia, !pollingDecoder else { return }
        pollingDecoder = true
        let rev = mediaID
        decoder.stats { [weak self] stat in
            guard let self else { return }
            self.pollingDecoder = false
            guard self.mediaID == rev, self.activeMedia, let stat else { return }
            self.updateDecoder(stat, now: ProcessInfo.processInfo.systemUptime)
        }
    }

    func decoderAction(_ stat: Playback.Stats, now: Double, running: Bool) -> PlaybackRecovery.Action {
        let eligible =
            running && followingLive && !paused && !scale.isTrackingDrag && !ended && !pending && now >= statusTime
        return recovery.inspect(
            stat, now: now, sourceTime: endTime, direct: directPlayback, awaitingFrame: awaitingFrame,
            eligible: eligible)
    }

    private func updateDecoder(_ stat: Playback.Stats, now: Double) {
        let action = decoderAction(stat, now: now, running: runner?.isRunning == true)
        if stat.error {
            activeMedia = false
            awaitingFrame = false
            setPauseEnabled(false)
            syncLiveDot()
        }
        switch action {
        case .reopenLive:
            notice("正在恢复直播画面…")
            command("seek", "-1")
            return
        case .replaceSource(let name):
            notice("正在重新获取当前画质的直播源…")
            command("refresh", "media:" + name)
            return
        case .exhausted:
            notice("画面仍未恢复，请刷新或切换清晰度。", error: true)
            return
        case .failed:
            notice("当前流无法解码，请切换清晰度或刷新。", error: true)
            return
        case .slow:
            notice("画面加载较慢，可以切换清晰度或刷新。", error: true)
        case .none:
            break
        }
        if !paused && stat.time > 0 { lastDecoded = mediaOffset + Int(stat.time) }
        if stat.width > 0 && stat.height > 0 {
            if decodedSize.0 != stat.width || decodedSize.1 != stat.height {
                decodedSize = (stat.width, stat.height)
                syncQualityTooltip()
            }
            if awaitingFrame {
                awaitingFrame = false
                setPauseEnabled(true)
                decoder.sound(volume.integerValue, muted)
                notice("")
                syncLiveDot()
            }
        }
    }
}
