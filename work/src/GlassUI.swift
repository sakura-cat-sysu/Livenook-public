import Cocoa
import QuartzCore

enum AppPalette {
    static let accent = srgb(0xB3BCED)
    static let accentFill = srgb(0x54629A)
    static let accentHover = srgb(0x626FA6)
    static let stageGlowInner = srgb(0x59689D)
    static let stageGlowOuter = srgb(0x2D385D)

    private static func srgb(_ rgb: UInt32) -> NSColor {
        NSColor(
            srgbRed: CGFloat((rgb >> 16) & 0xFF) / 255,
            green: CGFloat((rgb >> 8) & 0xFF) / 255,
            blue: CGFloat(rgb & 0xFF) / 255,
            alpha: 1)
    }
}

let glassHairline = NSColor.white.withAlphaComponent(0.11)
let surfaceBorder = NSColor.white.withAlphaComponent(0.08)

enum GlassMotion {
    static let easeOut = CAMediaTimingFunction(controlPoints: 0.22, 1.0, 0.36, 1.0)
    static let easeIn = CAMediaTimingFunction(controlPoints: 0.40, 0.0, 1.0, 1.0)

    static let quick: TimeInterval = 0.12
    static let normal: TimeInterval = 0.20
    static let hudShow: TimeInterval = 0.14
    static let hudHide: TimeInterval = 0.22
    static let panelShow: TimeInterval = 0.15
    static let panelHide: TimeInterval = 0.10

    #if QA
        static var instantInQA = true
    #endif

    static var prefersInstant: Bool {
        if NSWorkspace.shared.accessibilityDisplayShouldReduceMotion { return true }
        #if QA
            return instantInQA
        #else
            return false
        #endif
    }

    static func animate(
        _ duration: TimeInterval,
        timing: CAMediaTimingFunction = easeOut,
        _ changes: () -> Void,
        completion: (() -> Void)? = nil
    ) {
        if prefersInstant || duration <= 0 {
            NSAnimationContext.beginGrouping()
            NSAnimationContext.current.duration = 0
            NSAnimationContext.current.allowsImplicitAnimation = false
            changes()
            NSAnimationContext.endGrouping()
            completion?()
            return
        }
        NSAnimationContext.runAnimationGroup(
            { ctx in
                ctx.duration = duration
                ctx.timingFunction = timing
                ctx.allowsImplicitAnimation = true
                changes()
            },
            completionHandler: completion)
    }

    static func transaction(animated: Bool, duration: TimeInterval = quick, _ changes: () -> Void) {
        CATransaction.begin()
        if animated && !prefersInstant {
            CATransaction.setAnimationDuration(duration)
        } else {
            CATransaction.setDisableActions(true)
        }
        changes()
        CATransaction.commit()
    }

    static func springLayer(
        _ layer: CALayer,
        keyPath: String,
        from: Any?,
        to: Any?,
        stiffness: CGFloat = 320,
        damping: CGFloat = 24
    ) {
        if prefersInstant {
            layer.removeAnimation(forKey: keyPath)
            return
        }
        let anim = CASpringAnimation(keyPath: keyPath)
        anim.fromValue = from
        anim.toValue = to
        anim.mass = 1.0
        anim.stiffness = stiffness
        anim.damping = damping
        anim.duration = min(0.35, anim.settlingDuration)
        layer.add(anim, forKey: keyPath)
    }

    static func springScale(
        _ layer: CALayer?,
        in bounds: CGRect,
        to scale: CGFloat,
        stiffness: CGFloat = 440,
        damping: CGFloat = 24
    ) {
        guard let layer else { return }
        var transform = CATransform3DIdentity
        transform = CATransform3DTranslate(transform, bounds.midX, bounds.midY, 0)
        transform = CATransform3DScale(transform, scale, scale, 1)
        transform = CATransform3DTranslate(transform, -bounds.midX, -bounds.midY, 0)
        let previous = layer.presentation()?.transform ?? layer.transform
        layer.transform = transform
        if !prefersInstant {
            springLayer(
                layer, keyPath: "transform", from: previous, to: transform,
                stiffness: stiffness, damping: damping)
        }
    }

    static func springSlideIn(
        _ layer: CALayer?,
        offsetY: CGFloat,
        stiffness: CGFloat = 380,
        damping: CGFloat = 28
    ) {
        guard !prefersInstant, let layer else { return }
        let from = CATransform3DMakeTranslation(0, offsetY, 0)
        layer.transform = CATransform3DIdentity
        springLayer(
            layer, keyPath: "transform", from: from, to: CATransform3DIdentity,
            stiffness: stiffness, damping: damping)
    }
}

func hairline(color: NSColor = surfaceBorder, vertical: Bool = false, length: CGFloat? = nil) -> NSView {
    let line = NSView()
    line.wantsLayer = true
    line.layer?.backgroundColor = color.cgColor
    if vertical {
        line.widthAnchor.constraint(equalToConstant: 1).isActive = true
        if let length { line.heightAnchor.constraint(equalToConstant: length).isActive = true }
    } else {
        line.heightAnchor.constraint(equalToConstant: 1).isActive = true
        if let length { line.widthAnchor.constraint(equalToConstant: length).isActive = true }
    }
    return line
}

func styleSlider(_ slider: NSSlider, continuous: Bool = true) {
    slider.controlSize = .small
    slider.isContinuous = continuous
    slider.trackFillColor = AppPalette.accent
    if #available(macOS 26.0, *) { slider.tintProminence = .primary }
}

func observeFocusRing(
    box: NSView,
    for field: NSTextField,
    idleBorder: CGColor,
    activeBorder: CGColor = AppPalette.accent.withAlphaComponent(0.85).cgColor,
    idleBackground: CGColor? = nil,
    activeBackground: CGColor? = nil
) -> [NSObjectProtocol] {
    let apply: (Bool) -> Void = { [weak box] focused in
        GlassMotion.transaction(animated: true) {
            box?.layer?.borderColor = focused ? activeBorder : idleBorder
            if let bg = focused ? activeBackground : idleBackground {
                box?.layer?.backgroundColor = bg
            }
        }
    }
    return [
        NotificationCenter.default.addObserver(
            forName: NSControl.textDidBeginEditingNotification, object: field, queue: .main
        ) { _ in apply(true) },
        NotificationCenter.default.addObserver(
            forName: NSControl.textDidEndEditingNotification, object: field, queue: .main
        ) { _ in apply(false) },
    ]
}

extension NSView {
    func installHoverTracking(
        options: NSTrackingArea.Options = [.activeAlways, .mouseEnteredAndExited, .inVisibleRect]
    ) {
        for area in trackingAreas where area.owner as AnyObject === self { removeTrackingArea(area) }
        addTrackingArea(NSTrackingArea(rect: .zero, options: options, owner: self, userInfo: nil))
    }
}

final class GlassSurface: NSView {
    enum Style {
        case regular
        case sidebar
        case sheet
    }

    let contentView = NSView()
    var passthrough = false
    var isCapsule = false { didSet { syncCornerRadius() } }
    private let style: Style
    private var fixedRadius: CGFloat
    private var glassBacking: NSView?
    private var fallbackVisual: NSVisualEffectView?

    init(
        style: Style = .regular,
        cornerRadius: CGFloat = 14,
        interactive: Bool = false
    ) {
        self.style = style
        self.fixedRadius = cornerRadius
        super.init(frame: .zero)
        wantsLayer = true
        layer?.backgroundColor = NSColor.clear.cgColor
        contentView.translatesAutoresizingMaskIntoConstraints = false
        setupBacking(interactive: interactive)
    }

    required init?(coder: NSCoder) { fatalError() }

    private func setupBacking(interactive: Bool) {
        switch style {
        case .regular:
            if #available(macOS 26.0, *) {
                let glass = NSGlassEffectView()
                glass.style = .regular
                glass.cornerRadius = fixedRadius
                if interactive {
                    if #available(macOS 27.0, *) { glass.effectIsInteractive = true }
                }
                glass.contentView = contentView
                pinToEdges(glass)
                glassBacking = glass
                return
            }
            let vev = makeVisualEffect(material: .hudWindow, blending: .withinWindow)
            vev.wantsLayer = true
            vev.layer?.cornerRadius = fixedRadius
            vev.layer?.masksToBounds = true
            pinToEdges(vev)
            vev.pinToEdges(contentView)
            fallbackVisual = vev

        case .sidebar, .sheet:
            let material: NSVisualEffectView.Material = style == .sidebar ? .underWindowBackground : .sheet
            let vev = makeVisualEffect(material: material, blending: .behindWindow)
            vev.wantsLayer = true
            if fixedRadius > 0 {
                vev.layer?.cornerRadius = fixedRadius
                vev.layer?.masksToBounds = true
            }
            if style == .sidebar {
                let shade = NSView()
                shade.wantsLayer = true
                shade.layer?.backgroundColor =
                    NSColor(srgbRed: 0.032, green: 0.038, blue: 0.050, alpha: 0.42).cgColor
                vev.pinToEdges(shade)
            }
            pinToEdges(vev)
            vev.pinToEdges(contentView)
            fallbackVisual = vev
        }
    }

    private func makeVisualEffect(
        material: NSVisualEffectView.Material, blending: NSVisualEffectView.BlendingMode
    ) -> NSVisualEffectView {
        let vev = NSVisualEffectView()
        vev.material = material
        vev.blendingMode = blending
        vev.state = .followsWindowActiveState
        return vev
    }

    private func syncCornerRadius() {
        let radius = isCapsule ? max(0, bounds.height * 0.5) : fixedRadius
        if #available(macOS 26.0, *), let glass = glassBacking as? NSGlassEffectView {
            glass.cornerRadius = radius
        } else if let vev = fallbackVisual {
            vev.layer?.cornerRadius = radius
            vev.layer?.masksToBounds = radius > 0
        }
    }

    override func layout() {
        super.layout()
        if isCapsule { syncCornerRadius() }
    }

    override func hitTest(_ point: NSPoint) -> NSView? {
        guard !passthrough, !isHidden, alphaValue > 0.01 else { return nil }
        return super.hitTest(point)
    }
}

final class GlassCluster: NSView {
    let contentView = NSView()
    var passThroughEmptyGaps = false
    private var containerView: NSView?

    init(spacing: CGFloat = 10) {
        super.init(frame: .zero)
        contentView.translatesAutoresizingMaskIntoConstraints = false
        if #available(macOS 26.0, *) {
            let container = NSGlassEffectContainerView()
            container.spacing = spacing
            container.contentView = contentView
            pinToEdges(container)
            containerView = container
        } else {
            pinToEdges(contentView)
        }
    }

    required init?(coder: NSCoder) { fatalError() }

    override func hitTest(_ point: NSPoint) -> NSView? {
        guard !isHidden, alphaValue > 0.01 else { return nil }
        let hit = super.hitTest(point)
        guard passThroughEmptyGaps else { return hit }
        if hit === self || hit === contentView || hit === containerView || hit is NSStackView {
            return nil
        }
        return hit
    }
}

final class ScrimGradientView: NSView {
    enum Direction {
        case topDown
        case bottomUp
    }

    private let gradient = CAGradientLayer()

    init(direction: Direction, peakAlpha: CGFloat = 0.34) {
        super.init(frame: .zero)
        wantsLayer = true
        gradient.colors = [
            NSColor.black.withAlphaComponent(peakAlpha).cgColor,
            NSColor.black.withAlphaComponent(peakAlpha * 0.42).cgColor,
            NSColor.clear.cgColor,
        ]
        gradient.locations = [0.0, 0.55, 1.0]
        if direction == .topDown {
            gradient.startPoint = CGPoint(x: 0.5, y: 1.0)
            gradient.endPoint = CGPoint(x: 0.5, y: 0.0)
        } else {
            gradient.startPoint = CGPoint(x: 0.5, y: 0.0)
            gradient.endPoint = CGPoint(x: 0.5, y: 1.0)
        }
        layer?.addSublayer(gradient)
    }

    required init?(coder: NSCoder) { fatalError() }

    override func layout() {
        super.layout()
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        gradient.frame = bounds
        CATransaction.commit()
    }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }
}

final class GlassIconButton: NSButton {
    var activeFill = false { didSet { syncVisual(animated: true) } }
    private var hovered = false
    private var pressed = false

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        isBordered = false
        bezelStyle = .regularSquare
        imagePosition = .imageOnly
        title = ""
        layer?.masksToBounds = false
    }

    required init?(coder: NSCoder) { fatalError() }

    override var isEnabled: Bool {
        didSet {
            if !isEnabled {
                hovered = false
                pressed = false
            }
            syncVisual(animated: false)
        }
    }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        installHoverTracking()
    }

    override func mouseEntered(with event: NSEvent) {
        guard isEnabled else { return }
        hovered = true
        syncVisual(animated: true)
    }

    override func mouseExited(with event: NSEvent) {
        hovered = false
        syncVisual(animated: true)
    }

    override func mouseDown(with event: NSEvent) {
        guard isEnabled else { return }
        pressed = true
        GlassMotion.springScale(layer, in: bounds, to: 0.90, stiffness: 460)
        syncVisual(animated: false)
        super.mouseDown(with: event)
        pressed = false
        GlassMotion.springScale(layer, in: bounds, to: 1.0, stiffness: 460)
        syncVisual(animated: true)
    }

    override func layout() {
        super.layout()
        layer?.cornerRadius = min(bounds.width, bounds.height) * 0.5
    }

    private func syncVisual(animated: Bool) {
        let fill: NSColor
        if !isEnabled {
            fill = .clear
        } else if pressed {
            fill = activeFill ? AppPalette.accent.withAlphaComponent(0.28) : NSColor.white.withAlphaComponent(0.20)
        } else if hovered {
            fill = activeFill ? AppPalette.accent.withAlphaComponent(0.22) : NSColor.white.withAlphaComponent(0.13)
        } else if activeFill {
            fill = AppPalette.accent.withAlphaComponent(0.14)
        } else {
            fill = .clear
        }
        GlassMotion.transaction(animated: animated) {
            self.layer?.backgroundColor = fill.cgColor
        }
    }
}

final class GlassPillButton: NSButton {
    enum Style {
        case accent
        case subtle
        case ghost
    }

    var pillStyle: Style = .subtle { didSet { syncVisual(animated: false) } }
    var activeHighlight = false { didSet { syncVisual(animated: true) } }
    var horizontalPadding: CGFloat = 11 { didSet { invalidateIntrinsicContentSize() } }
    var fixedHeight: CGFloat = 28 { didSet { invalidateIntrinsicContentSize() } }
    var capsule = true { didSet { needsLayout = true } }
    private var hovered = false
    private var pressed = false

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        isBordered = false
        bezelStyle = .regularSquare
        font = .systemFont(ofSize: 12, weight: .medium)
        contentTintColor = NSColor.white.withAlphaComponent(0.92)
        syncVisual(animated: false)
    }

    required init?(coder: NSCoder) { fatalError() }

    override var title: String {
        didSet { syncTitleColor() }
    }

    override var font: NSFont? {
        didSet { syncTitleColor() }
    }

    override var intrinsicContentSize: NSSize {
        let base = super.intrinsicContentSize
        return NSSize(width: ceil(base.width) + horizontalPadding * 2, height: fixedHeight)
    }

    override var isEnabled: Bool {
        didSet {
            if !isEnabled {
                hovered = false
                pressed = false
            }
            syncVisual(animated: false)
        }
    }

    override func layout() {
        super.layout()
        layer?.cornerRadius = capsule ? bounds.height * 0.5 : 8
    }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        installHoverTracking()
    }

    override func mouseEntered(with event: NSEvent) {
        guard isEnabled else { return }
        hovered = true
        syncVisual(animated: true)
    }

    override func mouseExited(with event: NSEvent) {
        hovered = false
        syncVisual(animated: true)
    }

    override func mouseDown(with event: NSEvent) {
        guard isEnabled else { return }
        pressed = true
        GlassMotion.springScale(layer, in: bounds, to: 0.95)
        syncVisual(animated: false)
        super.mouseDown(with: event)
        pressed = false
        GlassMotion.springScale(layer, in: bounds, to: 1.0)
        syncVisual(animated: true)
    }

    private var foregroundColor: NSColor {
        let alpha: CGFloat = isEnabled ? 1.0 : 0.42
        switch pillStyle {
        case .accent:
            return NSColor.white.withAlphaComponent(alpha)
        case .subtle:
            let base = activeHighlight ? AppPalette.accent : NSColor.white.withAlphaComponent(0.92)
            return base.withAlphaComponent(base.alphaComponent * alpha)
        case .ghost:
            let base = activeHighlight ? AppPalette.accent : NSColor.white.withAlphaComponent(0.84)
            return base.withAlphaComponent(base.alphaComponent * alpha)
        }
    }

    private func syncTitleColor() {
        let fg = foregroundColor
        contentTintColor = fg
        guard !title.isEmpty else { return }
        let style = NSMutableParagraphStyle()
        style.alignment = .center
        style.lineBreakMode = .byTruncatingTail
        attributedTitle = NSAttributedString(
            string: title,
            attributes: [
                .foregroundColor: fg,
                .font: font ?? NSFont.systemFont(ofSize: 12, weight: .medium),
                .paragraphStyle: style,
            ])
    }

    private func syncVisual(animated: Bool) {
        let bg: NSColor
        let border: NSColor
        switch pillStyle {
        case .accent:
            if !isEnabled {
                bg = AppPalette.accentFill.withAlphaComponent(0.35)
            } else if pressed {
                bg = AppPalette.accentFill.blended(withFraction: 0.20, of: .black) ?? AppPalette.accentFill
            } else if hovered {
                bg = AppPalette.accentHover
            } else {
                bg = AppPalette.accentFill
            }
            border = NSColor.white.withAlphaComponent(0.18)
        case .subtle:
            if !isEnabled {
                bg = NSColor.white.withAlphaComponent(0.04)
            } else if pressed {
                bg =
                    activeHighlight
                    ? AppPalette.accent.withAlphaComponent(0.28) : NSColor.white.withAlphaComponent(0.20)
            } else if hovered {
                bg =
                    activeHighlight
                    ? AppPalette.accent.withAlphaComponent(0.22) : NSColor.white.withAlphaComponent(0.15)
            } else {
                bg =
                    activeHighlight
                    ? AppPalette.accent.withAlphaComponent(0.14) : NSColor.white.withAlphaComponent(0.09)
            }
            border = activeHighlight ? AppPalette.accent.withAlphaComponent(0.35) : glassHairline
        case .ghost:
            if !isEnabled {
                bg = .clear
            } else if pressed {
                bg =
                    activeHighlight
                    ? AppPalette.accent.withAlphaComponent(0.24) : NSColor.white.withAlphaComponent(0.16)
            } else if hovered {
                bg =
                    activeHighlight
                    ? AppPalette.accent.withAlphaComponent(0.16) : NSColor.white.withAlphaComponent(0.10)
            } else {
                bg = activeHighlight ? AppPalette.accent.withAlphaComponent(0.10) : .clear
            }
            border = .clear
        }
        syncTitleColor()
        GlassMotion.transaction(animated: animated) {
            self.layer?.backgroundColor = bg.cgColor
            self.layer?.borderWidth = border == .clear ? 0 : 0.75
            self.layer?.borderColor = border.cgColor
        }
    }
}

final class LivePulseDot: NSView {
    private let halo = CALayer()
    private let core = CALayer()
    private var pulsing = false
    private var tint: NSColor = AppPalette.accent

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        halo.opacity = 0
        layer?.addSublayer(halo)
        layer?.addSublayer(core)
        applyTint()
    }

    required init?(coder: NSCoder) { fatalError() }

    override var intrinsicContentSize: NSSize { NSSize(width: 8, height: 8) }

    func configure(color: NSColor, pulse: Bool) {
        tint = color
        applyTint()
        setPulsing(pulse)
    }

    override func viewDidChangeEffectiveAppearance() {
        super.viewDidChangeEffectiveAppearance()
        applyTint()
    }

    private func applyTint() {
        effectiveAppearance.performAsCurrentDrawingAppearance {
            core.backgroundColor = tint.cgColor
            halo.backgroundColor = tint.withAlphaComponent(0.45).cgColor
        }
    }

    private func setPulsing(_ active: Bool) {
        let next = active && !GlassMotion.prefersInstant
        guard next != pulsing else { return }
        pulsing = next
        halo.removeAllAnimations()
        if !pulsing {
            halo.opacity = 0
            return
        }
        let scale = CABasicAnimation(keyPath: "transform.scale")
        scale.fromValue = 1.0
        scale.toValue = 2.4
        let fade = CABasicAnimation(keyPath: "opacity")
        fade.fromValue = 0.65
        fade.toValue = 0.0
        let group = CAAnimationGroup()
        group.animations = [scale, fade]
        group.duration = 1.9
        group.repeatCount = .infinity
        group.timingFunction = GlassMotion.easeOut
        halo.add(group, forKey: "pulse")
    }

    override func layout() {
        super.layout()
        let side = min(bounds.width, bounds.height)
        let rect = CGRect(
            x: (bounds.width - side) * 0.5, y: (bounds.height - side) * 0.5, width: side, height: side)
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        core.frame = rect
        core.cornerRadius = side * 0.5
        halo.frame = rect
        halo.cornerRadius = side * 0.5
        CATransaction.commit()
    }
}
