import Cocoa
import QuartzCore

enum DanmakuArea: Int, Codable, CaseIterable {
    case quarter = 0
    case half = 1
    case threeQuarters = 2
    case full = 3

    var ratio: CGFloat {
        switch self {
        case .quarter: return 0.25
        case .half: return 0.50
        case .threeQuarters: return 0.75
        case .full: return 1.00
        }
    }

    var title: String {
        switch self {
        case .quarter: return "1/4"
        case .half: return "半屏"
        case .threeQuarters: return "3/4"
        case .full: return "全屏"
        }
    }
}

enum DanmakuSpeed: Int, Codable, CaseIterable {
    case slow = 0
    case normal = 1
    case fast = 2

    var duration: TimeInterval {
        switch self {
        case .slow: return 11.0
        case .normal: return 8.0
        case .fast: return 5.5
        }
    }

    var title: String {
        switch self {
        case .slow: return "慢"
        case .normal: return "适中"
        case .fast: return "快"
        }
    }
}

enum DanmakuDensity: Int, Codable, CaseIterable {
    case low = 0
    case medium = 1
    case high = 2

    var minGap: CGFloat {
        switch self {
        case .low: return 56
        case .medium: return 26
        case .high: return 12
        }
    }

    func maxActive(tracks: Int) -> Int {
        switch self {
        case .low: return max(5, tracks)
        case .medium: return max(16, tracks * 2)
        case .high: return max(36, tracks * 4)
        }
    }

    var title: String {
        switch self {
        case .low: return "精简"
        case .medium: return "适中"
        case .high: return "密集"
        }
    }
}

struct DanmakuConfig: Codable, Equatable {
    var enabled: Bool = true
    var opacity: Double = 0.85
    var area: DanmakuArea = .half
    var fontSize: Double = 20
    var speed: DanmakuSpeed = .normal
    var density: DanmakuDensity = .medium
    var dedupSpam: Bool = true
    var blockedKeywords: [String] = []

    static let defaults = DanmakuConfig()

    mutating func clamp() {
        opacity = min(1.0, max(0.20, opacity.isFinite ? opacity : 0.85))
        fontSize = min(32.0, max(14.0, fontSize.isFinite ? fontSize.rounded() : 20.0))
        var seen = Set<String>()
        var cleaned = [String]()
        for raw in blockedKeywords {
            let word = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !word.isEmpty else { continue }
            let clipped = String(word.prefix(40))
            let key = clipped.lowercased()
            if seen.insert(key).inserted {
                cleaned.append(clipped)
                if cleaned.count >= 100 { break }
            }
        }
        blockedKeywords = cleaned
    }
}

final class DanmakuStore {
    #if QA
        static let path = URL(
            fileURLWithPath: FileManager.default.currentDirectoryPath + "/work/build/qa-danmaku.json")
    #else
        static let path = AppIdentity.supportDirectory.appendingPathComponent("弹幕设置.json")
    #endif

    private(set) var config = DanmakuConfig.defaults

    init() {
        guard fm.fileExists(atPath: Self.path.path),
            let data = try? Data(contentsOf: Self.path),
            var loaded = try? JSONDecoder().decode(DanmakuConfig.self, from: data)
        else { return }
        loaded.clamp()
        config = loaded
    }

    func update(_ next: DanmakuConfig) {
        var clamped = next
        clamped.clamp()
        guard clamped != config else { return }
        config = clamped
        persist()
    }

    private func persist() {
        do {
            try fm.createDirectory(at: Self.path.deletingLastPathComponent(), withIntermediateDirectories: true)
            let encoder = JSONEncoder()
            encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
            let data = try encoder.encode(config)
            try data.write(to: Self.path, options: .atomic)
        } catch {}
    }
}

final class DanmakuFilter {
    static let spamWindow: TimeInterval = 3.0
    private var lowerKeywords = [String]()
    private var recent = [String: TimeInterval]()
    private var dedupEnabled = true
    private var lastPrune: TimeInterval = 0

    func configure(dedup: Bool, keywords: [String]) {
        dedupEnabled = dedup
        lowerKeywords = keywords.map { $0.lowercased() }.filter { !$0.isEmpty }
        if !dedup { recent.removeAll() }
    }

    func reset() {
        recent.removeAll()
        lastPrune = 0
    }

    func accepts(_ rawText: String, now: TimeInterval = ProcessInfo.processInfo.systemUptime) -> Bool {
        let text = rawText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { return false }
        let lowered = text.lowercased()
        for word in lowerKeywords where lowered.contains(word) { return false }
        guard dedupEnabled else { return true }
        if now - lastPrune > 5.0 || recent.count > 256 {
            recent = recent.filter { now - $0.value < Self.spamWindow }
            lastPrune = now
        }
        if let prev = recent[lowered], now - prev < Self.spamWindow { return false }
        recent[lowered] = now
        return true
    }
}

private final class DanmakuBullet {
    let text: String
    let layer: CALayer
    let track: Int
    var x: CGFloat
    var width: CGFloat
    var height: CGFloat
    var speed: CGFloat

    init(
        text: String, layer: CALayer, track: Int, x: CGFloat, width: CGFloat, height: CGFloat,
        speed: CGFloat
    ) {
        self.text = text
        self.layer = layer
        self.track = track
        self.x = x
        self.width = width
        self.height = height
        self.speed = speed
    }

    var rightX: CGFloat { x + width }
}

struct DanmakuQueue {
    private let capacity = 36
    private let maxWait: TimeInterval = 1.5
    private var items = [(text: String, arrival: TimeInterval)]()
    private var lastLaunch = -TimeInterval.infinity

    var isEmpty: Bool { items.isEmpty }

    mutating func append(_ texts: [String], at now: TimeInterval) {
        items.append(contentsOf: texts.suffix(capacity).map { ($0, now) })
        if items.count > capacity { items.removeFirst(items.count - capacity) }
    }

    mutating func popReady(at now: TimeInterval) -> String? {
        while let first = items.first, now - first.arrival > maxWait { items.removeFirst() }
        guard let first = items.first else { return nil }

        // Space small bursts across tracks. Share the oldest item's remaining time under load,
        // leaving 100 ms for display refresh jitter before expiry.
        let deadline = first.arrival + maxWait - 0.1
        let gap = min(0.30, max(1.0 / 60, (deadline - lastLaunch) / Double(items.count)))
        guard now >= lastLaunch + gap else { return nil }
        lastLaunch = now
        return items.removeFirst().text
    }
}

final class DanmakuOverlay: NSView {
    private let topInset: CGFloat = 10
    private let sidePadding: CGFloat = 4
    private let maxPoolSize = 48

    private var config = DanmakuConfig.defaults
    private var active = [DanmakuBullet]()
    private var queue = DanmakuQueue()
    private var pool = [CALayer]()
    private var displayLink: CADisplayLink?
    private var lastTick: TimeInterval = 0
    private var videoPaused = false
    private var replayHidden = false

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        layer?.backgroundColor = NSColor.clear.cgColor
        layer?.masksToBounds = true
        layer?.opacity = Float(config.opacity)
    }

    required init?(coder: NSCoder) { fatalError() }

    // Click-through overlay: never intercept double-click fullscreen or hover controls.
    override func hitTest(_ point: NSPoint) -> NSView? { nil }

    private var isVisibleAndRunning: Bool {
        config.enabled && !replayHidden && !videoPaused && bounds.width > 40 && bounds.height > 40
    }

    private var trackHeight: CGFloat { ceil(CGFloat(config.fontSize) * 1.42) }

    private var trackCount: Int {
        let usable = max(0, bounds.height * config.area.ratio - topInset)
        return max(1, Int(floor(usable / trackHeight)))
    }

    private func bulletSpeed(forWidth width: CGFloat) -> CGFloat {
        (max(120, bounds.width) + width) / CGFloat(config.speed.duration)
    }

    func apply(_ next: DanmakuConfig) {
        let wasEnabled = config.enabled
        let fontChanged = config.fontSize != next.fontSize
        let speedChanged = config.speed != next.speed
        let areaChanged = config.area != next.area
        config = next
        layer?.opacity = Float(config.opacity)
        if !config.enabled {
            clear()
            return
        }
        if !wasEnabled {
            syncDisplayLink()
            return
        }
        guard !active.isEmpty else { return }
        if fontChanged || areaChanged {
            relayoutActiveBullets(rerender: fontChanged)
            syncDisplayLink()
        } else if speedChanged {
            for bullet in active { bullet.speed = bulletSpeed(forWidth: bullet.width) }
        }
    }

    func setPaused(_ paused: Bool) {
        guard videoPaused != paused else { return }
        videoPaused = paused
        lastTick = 0
        syncDisplayLink()
    }

    func setReplayHidden(_ hidden: Bool) {
        guard replayHidden != hidden else { return }
        replayHidden = hidden
        isHidden = hidden
        if hidden {
            clear()
        } else {
            syncDisplayLink()
        }
    }

    func clear() {
        queue = DanmakuQueue()
        if !active.isEmpty {
            CATransaction.begin()
            CATransaction.setDisableActions(true)
            for bullet in active { recycle(bullet.layer) }
            active.removeAll()
            CATransaction.commit()
        }
        stopDisplayLink()
    }

    func enqueue(_ texts: [String]) {
        guard config.enabled && !replayHidden && !videoPaused else { return }
        guard bounds.width > 40 && bounds.height > 40 else { return }
        let clean = texts.compactMap { raw -> String? in
            let singleLine = raw.components(separatedBy: .whitespacesAndNewlines)
                .filter { !$0.isEmpty }
                .joined(separator: " ")
            guard !singleLine.isEmpty else { return nil }
            return String(singleLine.prefix(80))
        }
        guard !clean.isEmpty else { return }
        let now = ProcessInfo.processInfo.systemUptime
        queue.append(clean, at: now)
        if let text = queue.popReady(at: now) { spawn(text) }
        syncDisplayLink()
    }

    override func setFrameSize(_ newSize: NSSize) {
        super.setFrameSize(newSize)
        relayoutActiveBullets(rerender: false)
    }

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        if window == nil {
            stopDisplayLink()
        } else {
            syncDisplayLink()
        }
    }

    private func relayoutActiveBullets(rerender: Bool) {
        guard !active.isEmpty else { return }
        let maxTracks = trackCount
        let h = trackHeight
        let scale = rerender ? (window?.backingScaleFactor ?? NSScreen.main?.backingScaleFactor ?? 2.0) : 0
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        var kept = [DanmakuBullet]()
        for bullet in active {
            if bullet.track >= maxTracks {
                recycle(bullet.layer)
                continue
            }
            if rerender, let (image, size) = renderBulletImage(bullet.text, scale: scale) {
                bullet.width = size.width
                bullet.height = size.height
                bullet.layer.contents = image
                bullet.layer.contentsScale = scale
            }
            bullet.speed = bulletSpeed(forWidth: bullet.width)
            bullet.layer.frame = bulletFrame(
                x: bullet.x, track: bullet.track, width: bullet.width, height: bullet.height,
                trackHeight: h)
            kept.append(bullet)
        }
        active = kept
        CATransaction.commit()
    }

    private func bulletFrame(
        x: CGFloat, track: Int, width: CGFloat, height: CGFloat, trackHeight: CGFloat
    ) -> CGRect {
        let topY = bounds.height - topInset - CGFloat(track) * trackHeight
        let y = topY - height - max(0, (trackHeight - height) * 0.5)
        return CGRect(x: x, y: y, width: width, height: height)
    }

    private func renderBulletImage(_ text: String, scale: CGFloat) -> (CGImage, CGSize)? {
        let font = NSFont.systemFont(ofSize: CGFloat(config.fontSize), weight: .semibold)
        let strokeWidth = max(3.0, min(5.5, CGFloat(config.fontSize) * 0.20))
        let shadow = NSShadow()
        shadow.shadowColor = NSColor.black.withAlphaComponent(0.75)
        shadow.shadowBlurRadius = 2.0
        shadow.shadowOffset = NSSize(width: 0, height: -1)

        let strokeAttrs: [NSAttributedString.Key: Any] = [
            .font: font,
            .foregroundColor: NSColor.black.withAlphaComponent(0.92),
            .strokeColor: NSColor.black.withAlphaComponent(0.92),
            .strokeWidth: strokeWidth,
            .shadow: shadow,
        ]
        let fillAttrs: [NSAttributedString.Key: Any] = [
            .font: font,
            .foregroundColor: NSColor.white,
        ]
        let strokeStr = NSAttributedString(string: text, attributes: strokeAttrs)
        let fillStr = NSAttributedString(string: text, attributes: fillAttrs)
        let rawSize = fillStr.size()
        let width = ceil(rawSize.width) + sidePadding * 2
        let height = ceil(rawSize.height) + 4
        let pxW = max(1, Int(ceil(width * scale)))
        let pxH = max(1, Int(ceil(height * scale)))
        let raw = CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue
        guard
            let ctx = CGContext(
                data: nil,
                width: pxW,
                height: pxH,
                bitsPerComponent: 8,
                bytesPerRow: 0,
                space: CGColorSpaceCreateDeviceRGB(),
                bitmapInfo: raw)
        else { return nil }

        ctx.scaleBy(x: scale, y: scale)
        let prev = NSGraphicsContext.current
        NSGraphicsContext.current = NSGraphicsContext(cgContext: ctx, flipped: false)
        let origin = NSPoint(x: sidePadding, y: 2)
        strokeStr.draw(at: origin)
        fillStr.draw(at: origin)
        NSGraphicsContext.current = prev
        guard let image = ctx.makeImage() else { return nil }
        return (image, CGSize(width: width, height: height))
    }

    private func findTrack(bulletWidth: CGFloat, speed: CGFloat) -> Int? {
        let tracks = trackCount
        let maxBullets = config.density.maxActive(tracks: tracks)
        guard active.count < maxBullets else { return nil }
        let viewWidth = bounds.width
        let minGap = config.density.minGap

        var rightmost = [DanmakuBullet?](repeating: nil, count: tracks)
        for bullet in active where bullet.track < tracks {
            if let existing = rightmost[bullet.track] {
                if bullet.rightX > existing.rightX { rightmost[bullet.track] = bullet }
            } else {
                rightmost[bullet.track] = bullet
            }
        }
        for track in 0..<tracks {
            guard let prev = rightmost[track] else { return track }
            // Constraint 1: previous bullet must fully clear the right edge + gap.
            guard prev.rightX <= viewWidth - minGap else { continue }
            // Constraint 2: faster new bullet must not catch previous bullet before left exit.
            if speed > prev.speed {
                let prevExitTime = max(0, prev.rightX) / prev.speed
                let newArriveLeftTime = max(0, viewWidth - minGap) / speed
                guard prevExitTime <= newArriveLeftTime else { continue }
            }
            return track
        }
        return nil
    }

    private func spawn(_ text: String) {
        guard isVisibleAndRunning else { return }
        let scale = window?.backingScaleFactor ?? NSScreen.main?.backingScaleFactor ?? 2.0
        guard let (image, size) = renderBulletImage(text, scale: scale) else { return }
        let viewWidth = bounds.width
        let speed = bulletSpeed(forWidth: size.width)
        guard let track = findTrack(bulletWidth: size.width, speed: speed) else { return }

        let bulletLayer = pool.popLast() ?? CALayer()
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        bulletLayer.contents = image
        bulletLayer.contentsScale = scale
        bulletLayer.frame = bulletFrame(
            x: viewWidth, track: track, width: size.width, height: size.height, trackHeight: trackHeight)
        layer?.addSublayer(bulletLayer)
        CATransaction.commit()

        active.append(
            DanmakuBullet(
                text: text, layer: bulletLayer, track: track, x: viewWidth, width: size.width,
                height: size.height, speed: speed))
    }

    private func recycle(_ bulletLayer: CALayer) {
        bulletLayer.removeFromSuperlayer()
        bulletLayer.contents = nil
        if pool.count < maxPoolSize { pool.append(bulletLayer) }
    }

    private func syncDisplayLink() {
        let shouldRun = isVisibleAndRunning && (!active.isEmpty || !queue.isEmpty) && window != nil
        if shouldRun {
            if displayLink == nil {
                let link = self.displayLink(target: self, selector: #selector(tick(_:)))
                link.add(to: .main, forMode: .common)
                displayLink = link
                lastTick = 0
            }
        } else {
            stopDisplayLink()
        }
    }

    private func stopDisplayLink() {
        displayLink?.invalidate()
        displayLink = nil
        lastTick = 0
    }

    @objc private func tick(_ link: CADisplayLink) {
        guard isVisibleAndRunning else {
            stopDisplayLink()
            return
        }
        let now = link.timestamp
        let dt = lastTick > 0 ? min(0.05, max(0, now - lastTick)) : (1.0 / 60.0)
        lastTick = now

        if !queue.isEmpty, let text = queue.popReady(at: ProcessInfo.processInfo.systemUptime) {
            spawn(text)
        }

        if !active.isEmpty {
            CATransaction.begin()
            CATransaction.setDisableActions(true)
            var survivors = [DanmakuBullet]()
            survivors.reserveCapacity(active.count)
            for bullet in active {
                bullet.x -= bullet.speed * CGFloat(dt)
                if bullet.rightX <= -12 {
                    recycle(bullet.layer)
                } else {
                    var frame = bullet.layer.frame
                    frame.origin.x = bullet.x
                    bullet.layer.frame = frame
                    survivors.append(bullet)
                }
            }
            active = survivors
            CATransaction.commit()
        }

        if active.isEmpty && queue.isEmpty { stopDisplayLink() }
    }

    #if QA
        var activeSpeedsForQA: [CGFloat] { active.map(\.speed) }
    #endif

    deinit { stopDisplayLink() }
}

private final class AccentToggle: NSControl {
    var isOn: Bool = false {
        didSet {
            if oldValue != isOn {
                setAccessibilityValue(isOn ? 1 : 0)
                syncKnob(animated: window != nil)
            }
        }
    }
    var onToggle: ((Bool) -> Void)?
    private let trackLayer = CALayer()
    private let knobLayer = CALayer()

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        setAccessibilityRole(.checkBox)
        knobLayer.backgroundColor = NSColor.white.withAlphaComponent(0.96).cgColor
        knobLayer.shadowColor = NSColor.black.cgColor
        knobLayer.shadowOpacity = 0.25
        knobLayer.shadowRadius = 2
        knobLayer.shadowOffset = CGSize(width: 0, height: -1)
        layer?.addSublayer(trackLayer)
        layer?.addSublayer(knobLayer)
        syncKnob(animated: false)
    }

    required init?(coder: NSCoder) { fatalError() }

    override var intrinsicContentSize: NSSize { NSSize(width: 36, height: 20) }

    override func layout() {
        super.layout()
        syncKnob(animated: false)
    }

    override func mouseDown(with event: NSEvent) {
        guard isEnabled else { return }
        isOn.toggle()
        onToggle?(isOn)
    }

    private func syncKnob(animated: Bool) {
        let h = bounds.height > 0 ? bounds.height : 20
        let w = bounds.width > 0 ? bounds.width : 36
        let knobSize = max(4, h - 4)
        let targetX = isOn ? w - knobSize - 2 : 2
        let targetPos = CGPoint(x: targetX + knobSize * 0.5, y: h * 0.5)
        let prevPos = knobLayer.presentation()?.position ?? knobLayer.position

        CATransaction.begin()
        CATransaction.setDisableActions(!animated || GlassMotion.prefersInstant)
        CATransaction.setAnimationDuration(GlassMotion.quick)
        trackLayer.frame = CGRect(x: 0, y: 0, width: w, height: h)
        trackLayer.cornerRadius = h * 0.5
        trackLayer.backgroundColor = (isOn ? AppPalette.accentFill : NSColor.white.withAlphaComponent(0.16)).cgColor
        trackLayer.borderWidth = isOn ? 0 : 0.8
        trackLayer.borderColor = NSColor.white.withAlphaComponent(0.12).cgColor
        knobLayer.bounds = CGRect(x: 0, y: 0, width: knobSize, height: knobSize)
        knobLayer.cornerRadius = knobSize * 0.5
        knobLayer.position = targetPos
        CATransaction.commit()
        if animated && !GlassMotion.prefersInstant && prevPos != .zero {
            GlassMotion.springLayer(
                knobLayer, keyPath: "position", from: prevPos, to: targetPos, stiffness: 420, damping: 26)
        }
    }
}

private final class SegmentItemButton: NSButton {
    var isSelectedSegment = false { didSet { needsDisplay = true } }
    var isHovered = false { didSet { needsDisplay = true } }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        installHoverTracking()
    }

    override func mouseEntered(with event: NSEvent) { isHovered = true }
    override func mouseExited(with event: NSEvent) { isHovered = false }

    override func draw(_ dirtyRect: NSRect) {
        if !isSelectedSegment && isHovered {
            let pill = NSBezierPath(roundedRect: bounds, xRadius: 6, yRadius: 6)
            NSColor.white.withAlphaComponent(0.08).setFill()
            pill.fill()
        }
        let color = isSelectedSegment ? NSColor.white : NSColor.white.withAlphaComponent(0.76)
        let font = NSFont.systemFont(ofSize: 12, weight: isSelectedSegment ? .semibold : .regular)
        let style = NSMutableParagraphStyle()
        style.alignment = .center
        let textRect = NSRect(x: 0, y: (bounds.height - 16) / 2, width: bounds.width, height: 16)
        (title as NSString).draw(
            in: textRect,
            withAttributes: [.font: font, .foregroundColor: color, .paragraphStyle: style])
    }
}

private final class SegmentBar: NSView {
    private var buttons = [SegmentItemButton]()
    private let indicator = NSView()
    private let stack = NSStackView()
    var selectedIndex = 0 { didSet { syncSelection(animated: oldValue != selectedIndex && window != nil) } }
    var onSelect: ((Int) -> Void)?

    init(labels: [String]) {
        super.init(frame: .zero)
        wantsLayer = true
        layer?.cornerRadius = 8
        layer?.backgroundColor = NSColor.black.withAlphaComponent(0.22).cgColor
        layer?.borderWidth = 0.8
        layer?.borderColor = glassHairline.cgColor

        indicator.wantsLayer = true
        indicator.layer?.backgroundColor = AppPalette.accentFill.cgColor
        indicator.layer?.cornerRadius = 6
        indicator.layer?.borderWidth = 0.6
        indicator.layer?.borderColor = NSColor.white.withAlphaComponent(0.18).cgColor
        addSubview(indicator)

        stack.orientation = .horizontal
        stack.distribution = .fillEqually
        stack.spacing = 2
        stack.setContentHuggingPriority(.init(10), for: .horizontal)
        stack.translatesAutoresizingMaskIntoConstraints = false
        addSubview(stack)
        NSLayoutConstraint.activate([
            heightAnchor.constraint(equalToConstant: 26),
            stack.topAnchor.constraint(equalTo: topAnchor, constant: 2),
            stack.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -2),
            stack.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 2),
            stack.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -2),
        ])
        for (idx, text) in labels.enumerated() {
            let btn = SegmentItemButton()
            btn.title = text
            btn.isBordered = false
            btn.tag = idx
            btn.target = self
            btn.action = #selector(picked(_:))
            stack.addArrangedSubview(btn)
            buttons.append(btn)
        }
        syncSelection(animated: false)
    }

    required init?(coder: NSCoder) { fatalError() }

    override func layout() {
        super.layout()
        stack.layoutSubtreeIfNeeded()
        positionIndicator(animated: false)
    }

    private func syncSelection(animated: Bool) {
        for (idx, btn) in buttons.enumerated() { btn.isSelectedSegment = idx == selectedIndex }
        positionIndicator(animated: animated)
    }

    private func positionIndicator(animated: Bool) {
        guard buttons.indices.contains(selectedIndex) else { return }
        let target = buttons[selectedIndex].convert(buttons[selectedIndex].bounds, to: self)
        guard target.width > 0 else { return }
        let prevFrame = indicator.frame
        if animated && !GlassMotion.prefersInstant && prevFrame.width > 0 {
            let prevPos = indicator.layer?.presentation()?.position ?? indicator.layer?.position
            indicator.frame = target
            if let layer = indicator.layer, let prevPos {
                GlassMotion.springLayer(
                    layer, keyPath: "position", from: prevPos, to: layer.position, stiffness: 360, damping: 26)
            }
        } else {
            indicator.frame = target
        }
    }

    @objc private func picked(_ sender: NSButton) {
        guard sender.tag != selectedIndex else { return }
        selectedIndex = sender.tag
        onSelect?(selectedIndex)
    }
}

final class DanmakuSettingsController: NSViewController {
    private var config: DanmakuConfig
    private let onChange: (DanmakuConfig) -> Void

    private let enableToggle = AccentToggle()
    private let opacitySlider = NSSlider(value: 85, minValue: 20, maxValue: 100, target: nil, action: nil)
    private let opacityValue = label("85%", 11, .medium)
    private let areaBar = SegmentBar(labels: DanmakuArea.allCases.map(\.title))
    private let fontSlider = NSSlider(value: 20, minValue: 14, maxValue: 32, target: nil, action: nil)
    private let fontValue = label("20 pt", 11, .medium)
    private let speedBar = SegmentBar(labels: DanmakuSpeed.allCases.map(\.title))
    private let densityBar = SegmentBar(labels: DanmakuDensity.allCases.map(\.title))
    private let dedupToggle = AccentToggle()
    private let keywordInput = NSTextField()
    private let addKeywordButton = GlassPillButton(frame: .zero)
    private let keywordDoc = ListCanvas(frame: NSRect(x: 0, y: 0, width: 288, height: 74))
    private let keywordListStack = NSStackView()
    private let emptyKeywordLabel = label("暂无屏蔽词", 11)
    private var renderedKeywords = [String]()
    private var hasRenderedKeywords = false
    private var focusObservers = [NSObjectProtocol]()

    init(config: DanmakuConfig, onChange: @escaping (DanmakuConfig) -> Void) {
        self.config = config
        self.onChange = onChange
        super.init(nibName: nil, bundle: nil)
    }

    required init?(coder: NSCoder) { fatalError() }

    deinit {
        for obs in focusObservers { NotificationCenter.default.removeObserver(obs) }
    }

    func refresh(_ next: DanmakuConfig) {
        config = next
        syncUI()
    }

    override func loadView() {
        let root = NSView(frame: NSRect(x: 0, y: 0, width: 326, height: 426))
        root.appearance = NSAppearance(named: .darkAqua)

        let title = label("弹幕设置", 14, .semibold)
        title.textColor = .labelColor
        let reset = GlassPillButton(frame: .zero)
        reset.title = "恢复默认"
        reset.pillStyle = .ghost
        reset.activeHighlight = true
        reset.fixedHeight = 24
        reset.horizontalPadding = 8
        reset.font = .systemFont(ofSize: 12, weight: .medium)
        reset.target = self
        reset.action = #selector(resetDefaults)
        let header = row([title, stretch(NSView()), reset], 8)

        let topRule = hairline(color: NSColor.white.withAlphaComponent(0.10))

        enableToggle.setAccessibilityLabel("开启弹幕")
        enableToggle.onToggle = { [weak self] on in
            guard let self else { return }
            self.config.enabled = on
            self.onChange(self.config)
        }

        styleSlider(opacitySlider)
        opacitySlider.target = self
        opacitySlider.action = #selector(sliderChanged)
        opacityValue.font = .monospacedDigitSystemFont(ofSize: 11, weight: .medium)
        opacityValue.textColor = .secondaryLabelColor
        opacityValue.alignment = .right
        opacityValue.widthAnchor.constraint(equalToConstant: 38).isActive = true

        areaBar.onSelect = { [weak self] idx in
            guard let self else { return }
            self.config.area = DanmakuArea(rawValue: idx) ?? .half
            self.onChange(self.config)
        }

        styleSlider(fontSlider)
        fontSlider.target = self
        fontSlider.action = #selector(sliderChanged)
        fontValue.font = .monospacedDigitSystemFont(ofSize: 11, weight: .medium)
        fontValue.textColor = .secondaryLabelColor
        fontValue.alignment = .right
        fontValue.widthAnchor.constraint(equalToConstant: 38).isActive = true

        speedBar.onSelect = { [weak self] idx in
            guard let self else { return }
            self.config.speed = DanmakuSpeed(rawValue: idx) ?? .normal
            self.onChange(self.config)
        }

        densityBar.onSelect = { [weak self] idx in
            guard let self else { return }
            self.config.density = DanmakuDensity(rawValue: idx) ?? .medium
            self.onChange(self.config)
        }

        dedupToggle.setAccessibilityLabel("刷屏去重")
        dedupToggle.toolTip = "3 秒内完全相同的刷屏弹幕只显示一次"
        dedupToggle.onToggle = { [weak self] on in
            guard let self else { return }
            self.config.dedupSpam = on
            self.onChange(self.config)
        }

        let midRule = hairline(color: NSColor.white.withAlphaComponent(0.10))

        let filterHeading = label("屏蔽关键词", 12, .semibold)
        filterHeading.textColor = .labelColor
        let filterHint = label("仅屏蔽画面弹幕，右侧聊天区不受影响", 11)
        let filterHeader = row([filterHeading, stretch(NSView()), filterHint], 6)

        keywordInput.placeholderString = "输入屏蔽词后回车或点添加"
        keywordInput.isBezeled = false
        keywordInput.drawsBackground = false
        keywordInput.focusRingType = .none
        keywordInput.font = .systemFont(ofSize: 12)
        keywordInput.textColor = .labelColor
        keywordInput.cell?.isScrollable = true
        keywordInput.target = self
        keywordInput.action = #selector(addKeyword)

        let inputBox = NSView()
        let idleBorder = NSColor.white.withAlphaComponent(0.09).cgColor
        inputBox.wantsLayer = true
        inputBox.layer?.backgroundColor = NSColor.black.withAlphaComponent(0.24).cgColor
        inputBox.layer?.cornerRadius = 7
        inputBox.layer?.borderWidth = 1
        inputBox.layer?.borderColor = idleBorder
        inputBox.addSubview(keywordInput)
        keywordInput.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([
            inputBox.heightAnchor.constraint(equalToConstant: 28),
            keywordInput.leadingAnchor.constraint(equalTo: inputBox.leadingAnchor, constant: 8),
            keywordInput.trailingAnchor.constraint(equalTo: inputBox.trailingAnchor, constant: -8),
            keywordInput.centerYAnchor.constraint(equalTo: inputBox.centerYAnchor),
        ])
        focusObservers.append(
            contentsOf: observeFocusRing(box: inputBox, for: keywordInput, idleBorder: idleBorder))

        addKeywordButton.title = "添加"
        addKeywordButton.pillStyle = .accent
        addKeywordButton.capsule = false
        addKeywordButton.fixedHeight = 28
        addKeywordButton.horizontalPadding = 10
        addKeywordButton.font = .systemFont(ofSize: 12, weight: .semibold)
        addKeywordButton.widthAnchor.constraint(equalToConstant: 48).isActive = true
        addKeywordButton.heightAnchor.constraint(equalToConstant: 28).isActive = true
        addKeywordButton.target = self
        addKeywordButton.action = #selector(addKeyword)
        let inputRow = row([stretch(inputBox), addKeywordButton], 7)

        keywordListStack.orientation = .vertical
        keywordListStack.alignment = .leading
        keywordListStack.spacing = 4
        let listBox = NSView()
        listBox.wantsLayer = true
        listBox.layer?.cornerRadius = 7
        listBox.layer?.backgroundColor = NSColor.black.withAlphaComponent(0.18).cgColor
        listBox.layer?.borderWidth = 1
        listBox.layer?.borderColor = NSColor.white.withAlphaComponent(0.07).cgColor
        let listScroll = NSScrollView()
        listScroll.drawsBackground = false
        listScroll.hasVerticalScroller = true
        listScroll.scrollerStyle = .overlay
        listScroll.autohidesScrollers = true
        keywordDoc.addSubview(keywordListStack)
        keywordListStack.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([
            keywordListStack.topAnchor.constraint(equalTo: keywordDoc.topAnchor, constant: 6),
            keywordListStack.leadingAnchor.constraint(equalTo: keywordDoc.leadingAnchor, constant: 8),
            keywordListStack.trailingAnchor.constraint(equalTo: keywordDoc.trailingAnchor, constant: -8),
        ])
        listScroll.documentView = keywordDoc
        listBox.pinToEdges(listScroll)
        listBox.heightAnchor.constraint(equalToConstant: 78).isActive = true

        let stack = NSStackView(views: [
            header,
            topRule,
            toggleRow("开启弹幕", enableToggle),
            settingRow("不透明度", row([stretch(opacitySlider), opacityValue], 8)),
            settingRow("显示区域", areaBar),
            settingRow("字号大小", row([stretch(fontSlider), fontValue], 8)),
            settingRow("滚动速度", speedBar),
            settingRow("弹幕密度", densityBar),
            toggleRow("刷屏去重", dedupToggle),
            midRule,
            filterHeader,
            inputRow,
            listBox,
        ])
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 10
        stack.setCustomSpacing(8, after: header)
        stack.setCustomSpacing(10, after: topRule)
        stack.setCustomSpacing(10, after: midRule)
        stack.setCustomSpacing(8, after: filterHeader)
        stack.translatesAutoresizingMaskIntoConstraints = false
        root.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.topAnchor.constraint(equalTo: root.topAnchor, constant: 14),
            stack.bottomAnchor.constraint(equalTo: root.bottomAnchor, constant: -14),
            stack.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            stack.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),
        ])
        for v in stack.arrangedSubviews {
            v.widthAnchor.constraint(equalTo: stack.widthAnchor).isActive = true
        }
        view = root
        syncUI()
    }

    private func settingRow(_ name: String, _ control: NSView) -> NSView {
        let nameLabel = label(name, 12, .medium)
        nameLabel.textColor = .labelColor
        nameLabel.widthAnchor.constraint(equalToConstant: 60).isActive = true
        let container = NSView()
        container.addSubview(nameLabel)
        container.addSubview(control)
        nameLabel.translatesAutoresizingMaskIntoConstraints = false
        control.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([
            nameLabel.leadingAnchor.constraint(equalTo: container.leadingAnchor),
            nameLabel.centerYAnchor.constraint(equalTo: container.centerYAnchor),
            control.leadingAnchor.constraint(equalTo: nameLabel.trailingAnchor, constant: 10),
            control.trailingAnchor.constraint(equalTo: container.trailingAnchor),
            control.topAnchor.constraint(equalTo: container.topAnchor),
            control.bottomAnchor.constraint(equalTo: container.bottomAnchor),
        ])
        return container
    }

    private func toggleRow(_ name: String, _ toggle: AccentToggle) -> NSView {
        let nameLabel = label(name, 12, .medium)
        nameLabel.textColor = .labelColor
        return row([nameLabel, stretch(NSView()), toggle], 10)
    }

    private func syncUI() {
        enableToggle.isOn = config.enabled
        let pct = Int((config.opacity * 100).rounded())
        if Int(opacitySlider.doubleValue.rounded()) != pct { opacitySlider.doubleValue = Double(pct) }
        opacityValue.stringValue = "\(pct)%"
        areaBar.selectedIndex = config.area.rawValue
        let pt = Int(config.fontSize.rounded())
        if Int(fontSlider.doubleValue.rounded()) != pt { fontSlider.doubleValue = Double(pt) }
        fontValue.stringValue = "\(pt) pt"
        speedBar.selectedIndex = config.speed.rawValue
        densityBar.selectedIndex = config.density.rawValue
        dedupToggle.isOn = config.dedupSpam
        if !hasRenderedKeywords || renderedKeywords != config.blockedKeywords { rebuildKeywordList() }
    }

    private func rebuildKeywordList() {
        hasRenderedKeywords = true
        renderedKeywords = config.blockedKeywords
        for v in keywordListStack.arrangedSubviews {
            keywordListStack.removeArrangedSubview(v)
            v.removeFromSuperview()
        }
        if config.blockedKeywords.isEmpty {
            keywordListStack.addArrangedSubview(emptyKeywordLabel)
            keywordDoc.frame.size.height = 74
            return
        }
        for (idx, word) in config.blockedKeywords.enumerated() {
            let wordLabel = label(word, 12)
            wordLabel.textColor = .labelColor
            let del = GlassIconButton(frame: .zero)
            del.image = NSImage(systemSymbolName: "xmark.circle.fill", accessibilityDescription: "移除屏蔽词")
            del.symbolConfiguration = .init(pointSize: 12, weight: .medium)
            del.contentTintColor = .secondaryLabelColor
            del.widthAnchor.constraint(equalToConstant: 20).isActive = true
            del.heightAnchor.constraint(equalToConstant: 20).isActive = true
            del.tag = idx
            del.target = self
            del.action = #selector(removeKeyword(_:))
            let item = row([stretch(wordLabel), del], 6)
            item.widthAnchor.constraint(equalToConstant: 272).isActive = true
            keywordListStack.addArrangedSubview(item)
        }
        keywordDoc.frame.size.height = max(74, CGFloat(config.blockedKeywords.count) * 24 + 14)
    }

    @objc private func sliderChanged() {
        config.opacity = opacitySlider.doubleValue.rounded() / 100.0
        config.fontSize = fontSlider.doubleValue.rounded()
        opacityValue.stringValue = "\(Int(opacitySlider.doubleValue.rounded()))%"
        fontValue.stringValue = "\(Int(fontSlider.doubleValue.rounded())) pt"
        onChange(config)
    }

    @objc private func addKeyword() {
        let raw = keywordInput.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        keywordInput.stringValue = ""
        guard !raw.isEmpty else { return }
        config.blockedKeywords.append(raw)
        config.clamp()
        rebuildKeywordList()
        onChange(config)
    }

    @objc private func removeKeyword(_ sender: NSButton) {
        guard config.blockedKeywords.indices.contains(sender.tag) else { return }
        config.blockedKeywords.remove(at: sender.tag)
        rebuildKeywordList()
        onChange(config)
    }

    @objc private func resetDefaults() {
        config = DanmakuConfig.defaults
        syncUI()
        onChange(config)
    }
}

extension Companion {
    func setupDanmaku() {
        let cfg = danmakuStore.config
        danmakuFilter.configure(dedup: cfg.dedupSpam, keywords: cfg.blockedKeywords)
        danmaku.apply(cfg)
        danmakuPopover.behavior = .transient
        danmakuPopover.appearance = NSAppearance(named: .darkAqua)
        let controller = DanmakuSettingsController(config: cfg) { [weak self] next in
            self?.applyDanmakuConfig(next)
        }
        danmakuSettingsController = controller
        danmakuPopover.contentViewController = controller
        NotificationCenter.default.addObserver(
            self, selector: #selector(danmakuPopoverClosed), name: NSPopover.didCloseNotification,
            object: danmakuPopover)
        syncDanmakuButtons()
    }

    func applyDanmakuConfig(_ next: DanmakuConfig) {
        danmakuStore.update(next)
        let saved = danmakuStore.config
        danmakuFilter.configure(dedup: saved.dedupSpam, keywords: saved.blockedKeywords)
        danmaku.apply(saved)
        danmakuSettingsController?.refresh(saved)
        syncDanmakuButtons()
    }

    func syncDanmakuButtons() {
        let on = danmakuStore.config.enabled
        let img = NSImage(
            systemSymbolName: on ? "captions.bubble.fill" : "captions.bubble",
            accessibilityDescription: on ? "关闭弹幕" : "开启弹幕")
        let tint: NSColor = on ? AppPalette.accent : .secondaryLabelColor
        let tip = on ? "关闭弹幕（⇧⌘D）" : "开启弹幕（⇧⌘D）"
        for btn in [danmakuButton, miniDanmakuButton] {
            btn.image = img
            btn.contentTintColor = tint
            btn.toolTip = tip
        }
        danmakuMenuItem?.title = on ? "隐藏弹幕" : "显示弹幕"
    }

    @objc func toggleDanmaku() {
        var next = danmakuStore.config
        next.enabled.toggle()
        applyDanmakuConfig(next)
        if welcome.isHidden { showToast(next.enabled ? "已开启弹幕" : "已关闭弹幕") }
    }

    @objc func showDanmakuSettings() {
        if danmakuPopover.isShown {
            danmakuPopover.close()
            return
        }
        danmakuSettingsController?.refresh(danmakuStore.config)
        if immersive { revealControls() } else { showWindowControls(true) }
        let anchor: NSView
        if miniMode, miniDanmakuButton.window != nil {
            anchor = miniDanmakuButton
        } else if !danmakuSettingsButton.isHiddenOrHasHiddenAncestor, danmakuSettingsButton.window != nil {
            anchor = danmakuSettingsButton
        } else {
            anchor = stage
        }
        danmakuPopover.show(relativeTo: anchor.bounds, of: anchor, preferredEdge: .maxY)
        danmakuPopover.contentViewController?.view.window?.makeFirstResponder(nil)
    }

    @objc func danmakuPopoverClosed() {
        if immersive { revealControls() } else { syncWindowControls() }
    }

    func feedDanmaku(_ texts: [String]) {
        guard danmakuStore.config.enabled, !paused, followingLive, !texts.isEmpty else { return }
        let passed = texts.filter { danmakuFilter.accepts($0) }
        guard !passed.isEmpty else { return }
        danmaku.enqueue(passed)
    }
}
