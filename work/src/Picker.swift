import Cocoa
import QuartzCore

private final class PickerRow: NSButton {
    var focused = false { didSet { needsDisplay = true } }
    var selected = false
    var dimmed = false
    var hasTopSeparator = false
    var hovered: ((Int) -> Void)?

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        installHoverTracking()
    }

    override func mouseEntered(with event: NSEvent) { hovered?(tag) }

    override func draw(_ rect: NSRect) {
        if hasTopSeparator {
            NSColor.white.withAlphaComponent(0.12).setFill()
            NSRect(x: 10, y: bounds.minY + 0.5, width: max(0, bounds.width - 20), height: 0.7).fill()
        }
        if focused || isHighlighted {
            NSColor.white.withAlphaComponent(isHighlighted ? 0.18 : 0.11).setFill()
            NSBezierPath(roundedRect: bounds.insetBy(dx: 5, dy: 1.5), xRadius: 7, yRadius: 7).fill()
        }
        let color = selected ? AppPalette.accent : (dimmed ? NSColor.white.withAlphaComponent(0.62) : NSColor.white)
        let style = NSMutableParagraphStyle()
        style.lineBreakMode = .byTruncatingTail
        let f = NSFont.systemFont(ofSize: 12, weight: selected ? .semibold : .regular)
        (title as NSString).draw(
            in: NSRect(x: 11, y: bounds.midY - 8, width: bounds.width - 31, height: 17),
            withAttributes: [.font: f, .foregroundColor: color, .paragraphStyle: style])
        if selected {
            let check = NSBezierPath()
            check.move(to: NSPoint(x: bounds.maxX - 18, y: bounds.midY))
            check.line(to: NSPoint(x: bounds.maxX - 15, y: bounds.midY + 3))
            check.line(to: NSPoint(x: bounds.maxX - 10, y: bounds.midY - 3))
            check.lineWidth = 1.7
            check.lineCapStyle = .round
            check.lineJoinStyle = .round
            color.setStroke()
            check.stroke()
        }
    }
}

// Keep the panel edges tied to the control, independent of the selected row and macOS menu insets.
final class ChoicePicker: NSButton {
    private(set) var itemTitles = [String]()
    private(set) var indexOfSelectedItem = -1
    var onChange: (() -> Void)?
    var onAction: ((Int) -> Void)?
    var actionIndices = Set<Int>()
    var dimmedIndices = Set<Int>()
    var separatorBeforeIndex: Int?
    private(set) var panel: NSPanel?
    private var listeners = [NSObjectProtocol]()
    private var monitor: Any?
    private var choices = [PickerRow]()
    private var highlight = 0
    private var pointerInside = false
    var opensAbove = false
    var fitsTitle = false { didSet { invalidateIntrinsicContentSize() } }
    var single = false {
        didSet {
            invalidateIntrinsicContentSize()
            needsDisplay = true
        }
    }
    var didDismiss: (() -> Void)?

    private func titleWidth(_ text: String) -> CGFloat {
        let f = font ?? NSFont.systemFont(ofSize: 12.5, weight: .medium)
        return ceil((text as NSString).size(withAttributes: [.font: f]).width)
    }

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        title = ""
        isBordered = false
        bezelStyle = .regularSquare
        font = .systemFont(ofSize: 12.5, weight: .medium)
        target = self
        action = #selector(showChoices)
        setAccessibilityRole(.popUpButton)
    }

    required init?(coder: NSCoder) { fatalError() }

    override var alignmentRectInsets: NSEdgeInsets { NSEdgeInsetsZero }

    override var intrinsicContentSize: NSSize {
        guard fitsTitle else { return NSSize(width: 88, height: 28) }
        return NSSize(width: min(180, max(20, titleWidth(title)) + (single ? 20 : 36)), height: 26)
    }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        installHoverTracking()
    }

    override func mouseEntered(with event: NSEvent) {
        guard isEnabled else { return }
        pointerInside = true
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        pointerInside = false
        needsDisplay = true
    }

    func addItems(withTitles items: [String]) { for item in items { addItem(withTitle: item) } }

    func addItem(withTitle item: String) {
        itemTitles.append(item)
        if indexOfSelectedItem < 0 { selectItem(at: 0) }
    }

    func removeAllItems() {
        dismiss()
        itemTitles = []
        actionIndices = []
        dimmedIndices = []
        separatorBeforeIndex = nil
        indexOfSelectedItem = -1
        title = ""
    }

    func selectItem(at i: Int) {
        guard itemTitles.indices.contains(i) else { return }
        indexOfSelectedItem = i
        title = itemTitles[i]
        invalidateIntrinsicContentSize()
        setAccessibilityValue(title)
        needsDisplay = true
    }

    override func draw(_ rect: NSRect) {
        let radius = min(9.5, bounds.height * 0.44)
        let shape = NSBezierPath(roundedRect: bounds.insetBy(dx: 0.4, dy: 0.4), xRadius: radius, yRadius: radius)
        let alpha: CGFloat
        if isHighlighted || panel != nil {
            alpha = 0.20
        } else if pointerInside && isEnabled {
            alpha = 0.14
        } else {
            alpha = 0.085
        }
        NSColor.white.withAlphaComponent(alpha).setFill()
        shape.fill()
        NSColor.white.withAlphaComponent(panel != nil ? 0.22 : 0.11).setStroke()
        shape.lineWidth = 0.75
        shape.stroke()

        let style = NSMutableParagraphStyle()
        style.lineBreakMode = .byTruncatingTail
        let f = font ?? .systemFont(ofSize: 12.5, weight: .medium)
        let color = NSColor.white.withAlphaComponent(isEnabled || single ? 0.94 : 0.54)
        if single { style.alignment = .center }
        (title as NSString).draw(
            in: NSRect(
                x: single ? 0 : 10, y: bounds.midY - 8, width: single ? bounds.width : max(0, bounds.width - 29),
                height: 17),
            withAttributes: [.font: f, .foregroundColor: color, .paragraphStyle: style])
        if single { return }
        let arrow = NSBezierPath()
        let x = bounds.maxX - 12.5
        let y = bounds.midY
        let dir: CGFloat = (opensAbove != isFlipped) ? 1 : -1
        arrow.move(to: NSPoint(x: x - 3.3, y: y - dir * 1.4))
        arrow.line(to: NSPoint(x: x, y: y + dir * 1.9))
        arrow.line(to: NSPoint(x: x + 3.3, y: y - dir * 1.4))
        arrow.lineWidth = 1.5
        arrow.lineCapStyle = .round
        arrow.lineJoinStyle = .round
        color.setStroke()
        arrow.stroke()
    }

    func dismiss(then selection: () -> Void = {}) {
        if let monitor { NSEvent.removeMonitor(monitor) }
        monitor = nil
        for obs in listeners { NotificationCenter.default.removeObserver(obs) }
        listeners.removeAll()
        let closing = panel
        let wasOpen = closing != nil
        panel = nil
        choices = []
        needsDisplay = true
        if let closing {
            GlassMotion.animate(
                GlassMotion.panelHide, timing: GlassMotion.easeIn,
                {
                    closing.animator().alphaValue = 0
                },
                completion: {
                    closing.parent?.removeChildWindow(closing)
                    closing.orderOut(nil)
                })
        }
        // Resolve the clicked row before a dismissal handler can replace the menu.
        selection()
        if wasOpen { didDismiss?() }
    }

    private func focus(_ index: Int) {
        guard choices.indices.contains(index) else { return }
        highlight = index
        for b in choices { b.focused = b.tag == index }
        choices[index].scrollToVisible(choices[index].bounds)
    }

    @objc private func click(_ button: PickerRow) { choose(button.tag) }

    func choose(_ index: Int) {
        guard itemTitles.indices.contains(index) else { return }
        if actionIndices.contains(index) {
            dismiss { onAction?(index) }
            return
        }
        let changed = indexOfSelectedItem != index
        selectItem(at: index)
        dismiss {
            if changed { onChange?() }
        }
    }

    @objc func showChoices() {
        if panel != nil {
            dismiss()
            return
        }
        guard let win = window, let screen = win.screen, isEnabled, !itemTitles.isEmpty else { return }
        let anchor = win.convertToScreen(convert(bounds, to: nil))
        let safe = screen.visibleFrame
        let up = safe.maxY - anchor.maxY - 6
        let down = anchor.minY - safe.minY - 6
        let contentHeight = CGFloat(itemTitles.count) * 30 + 10
        let height = min(contentHeight, 310, max(up, down))
        let above = opensAbove ? up >= height : down < height
        // When another quality name is longer, keep the right edge fixed and expand to the left.
        let widest = itemTitles.map { titleWidth($0) }.max() ?? 0
        let width = fitsTitle ? max(anchor.width, min(296, widest + 36)) : anchor.width
        let box = NSRect(
            x: max(safe.minX, anchor.maxX - width), y: above ? anchor.maxY + 6 : anchor.minY - height - 6,
            width: width, height: height)
        let child = NSPanel(
            contentRect: box, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        child.backgroundColor = .clear
        child.isOpaque = false
        child.hasShadow = true
        child.isReleasedWhenClosed = false
        child.appearance = win.appearance
        child.collectionBehavior = [.fullScreenAuxiliary, .transient]

        let outer = GlassSurface(style: .regular, cornerRadius: 12, interactive: false)
        outer.frame = NSRect(origin: .zero, size: box.size)
        child.contentView = outer

        let scroll = NSScrollView(frame: outer.bounds.insetBy(dx: 0, dy: 5))
        scroll.drawsBackground = false
        scroll.hasVerticalScroller = height < contentHeight
        scroll.scrollerStyle = .overlay
        let list = ListCanvas(frame: NSRect(x: 0, y: 0, width: box.width, height: contentHeight - 10))
        for (i, item) in itemTitles.enumerated() {
            let b = PickerRow(frame: NSRect(x: 0, y: CGFloat(i) * 30, width: box.width, height: 30))
            b.title = item
            b.toolTip = item
            b.isBordered = false
            b.tag = i
            b.target = self
            b.action = #selector(click(_:))
            b.selected = i == indexOfSelectedItem
            b.dimmed = dimmedIndices.contains(i)
            b.hasTopSeparator = separatorBeforeIndex == i
            b.hovered = { [weak self] i in self?.focus(i) }
            list.addSubview(b)
            choices.append(b)
        }
        scroll.documentView = list
        outer.contentView.addSubview(scroll)

        panel = child
        child.alphaValue = GlassMotion.prefersInstant ? 1 : 0
        win.addChildWindow(child, ordered: .above)
        child.orderFront(nil)
        focus(max(0, indexOfSelectedItem))
        needsDisplay = true

        if !GlassMotion.prefersInstant {
            GlassMotion.springSlideIn(outer.layer, offsetY: above ? -5 : 5, stiffness: 400, damping: 28)
            GlassMotion.animate(GlassMotion.panelShow, timing: GlassMotion.easeOut) {
                child.animator().alphaValue = 1
            }
        }

        for name in [
            NSWindow.didResignKeyNotification, NSWindow.willCloseNotification, NSWindow.didMoveNotification,
            NSWindow.didResizeNotification, NSWindow.willEnterFullScreenNotification,
            NSWindow.willExitFullScreenNotification,
        ] {
            listeners.append(
                NotificationCenter.default.addObserver(forName: name, object: win, queue: .main) { [weak self] _ in
                    self?.dismiss()
                })
        }
        monitor = NSEvent.addLocalMonitorForEvents(matching: [.leftMouseDown, .rightMouseDown, .keyDown]) {
            [weak self] event in
            guard let self else { return event }
            if event.type == .keyDown {
                switch event.keyCode {
                case 53: self.dismiss()
                case 125: self.focus(min(self.highlight + 1, self.itemTitles.count - 1))
                case 126: self.focus(max(self.highlight - 1, 0))
                case 36, 76, 49: self.choose(self.highlight)
                default:
                    self.dismiss()
                    return event
                }
                return nil
            }
            if event.window !== self.panel {
                let same =
                    event.window === self.window
                    && self.bounds.contains(self.convert(event.locationInWindow, from: nil))
                self.dismiss()
                if same { return nil }
            }
            return event
        }
    }
}
