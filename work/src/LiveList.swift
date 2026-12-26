import Cocoa

enum Broadcast: String {
    case live, offline, replay, unknown, checking
    var title: String {
        switch self {
        case .live: return "直播中"
        case .offline: return "未开播"
        case .replay: return "轮播中"
        case .unknown: return "未知"
        case .checking: return "查询中"
        }
    }
    var tint: NSColor {
        switch self {
        case .live: return AppPalette.accent
        case .replay: return .systemOrange
        case .checking: return .systemBlue
        default: return .secondaryLabelColor
        }
    }
}

final class StatusChecks {
    var states = [String: Broadcast]()
    private(set) var authors = [String: String]()
    private(set) var launchFailed = false
    var checked: Date?
    private var process: Process?
    var busy: Bool { process != nil }
    private var received = Set<String>()
    var progress: Int { received.count }
    var total: Int { states.count }
    var changed: (() -> Void)?

    func stop() {
        if let process, process.isRunning { process.terminate() }
        process = nil
        received.removeAll()
    }
    func refresh(_ rooms: [SavedRoom], force: Bool = false) {
        let addresses = rooms.map { $0.link.address }
        let requested = Set(addresses)
        authors = authors.filter { requested.contains($0.key) }
        guard !addresses.isEmpty else {
            stop()
            states.removeAll()
            checked = nil
            return
        }
        if requested == Set(states.keys) {
            if busy { return }
            if !force, let checked, Date().timeIntervalSince(checked) < 60 { return }
        }
        guard PythonBridge.available("live_status.py") else {
            stop()
            launchFailed = true
            checked = nil
            states = Dictionary(uniqueKeysWithValues: requested.map { ($0, .unknown) })
            changed?()
            return
        }
        let input = Pipe()
        let output = Pipe()
        let child = PythonBridge.process(
            "live_status.py", arguments: ["--with-author"], input: input, output: output)
        begin(child, addresses: requested)
        do { try child.run() } catch {
            launchFailed = true
            finish(child)
            return
        }
        changed?()
        DispatchQueue.global(qos: .utility).async { [weak self] in
            let writer = input.fileHandleForWriting
            try? writer.write(contentsOf: JSONEncoder().encode(addresses))
            try? writer.close()
            PythonBridge.readLines([String].self, from: output) { pair in
                DispatchQueue.main.async { [weak self] in
                    self?.accept(pair, from: child)
                }
            }
            child.waitUntilExit()
            DispatchQueue.main.async { [weak self] in
                self?.finish(child)
            }
        }
    }

    func begin(_ child: Process, addresses: Set<String>) {
        stop()
        launchFailed = false
        states = Dictionary(uniqueKeysWithValues: addresses.map { ($0, states[$0] ?? .checking) })
        process = child
    }

    func accept(_ row: [String], from child: Process) {
        guard process === child, row.count == 2 || row.count == 3,
            states[row[0]] != nil, let value = Broadcast(rawValue: row[1]), value != .checking
        else { return }
        received.insert(row[0])
        states[row[0]] = value
        if row.count == 3 {
            let name = Self.author(row[2])
            if !name.isEmpty { authors[row[0]] = name }
        }
        changed?()
    }

    static func author(_ raw: String) -> String {
        let name = raw.split(whereSeparator: { $0.isNewline }).joined(separator: " ")
        return String(name.trimmingCharacters(in: .whitespacesAndNewlines).prefix(80))
    }

    func finish(_ child: Process) {
        guard process === child else { return }
        process = nil
        checked = Date()
        for link in Array(states.keys) where !received.contains(link) { states[link] = .unknown }
        changed?()
    }
    func sorted(_ rooms: [SavedRoom]) -> [SavedRoom] {
        rooms.filter { states[$0.link.address] == .live } + rooms.filter { states[$0.link.address] != .live }
    }
}

final class ListCanvas: NSView {
    override var isFlipped: Bool { true }
}
final class RoomButton: NSButton {
    var address = ""
    var hover: NSView?
    var hoverAlpha: CGFloat = 0.09

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if hover != nil {
            installHoverTracking(options: [.activeInKeyWindow, .mouseEnteredAndExited, .inVisibleRect])
        }
    }

    override func mouseEntered(with event: NSEvent) {
        GlassMotion.transaction(animated: true) {
            hover?.layer?.backgroundColor = NSColor.white.withAlphaComponent(hoverAlpha).cgColor
        }
    }

    override func mouseExited(with event: NSEvent) {
        GlassMotion.transaction(animated: true) {
            hover?.layer?.backgroundColor = NSColor.clear.cgColor
        }
    }
}

final class RoomList: NSViewController {
    weak var owner: Companion?
    let scroll = NSScrollView()
    let canvas = ListCanvas()
    let refresh = GlassIconButton(frame: .zero)
    let heading = label("", 14, .semibold)
    let foot = label("", 11)
    var rows = [SavedRoom]()
    var badges = [String: (LivePulseDot, NSTextField)]()

    override func loadView() {
        let root = ListCanvas(frame: NSRect(x: 0, y: 0, width: 344, height: 150))
        root.appearance = NSAppearance(named: .darkAqua)
        view = root
        heading.frame = NSRect(x: 16, y: 14, width: 200, height: 22)
        heading.textColor = .labelColor
        refresh.frame = NSRect(x: 300, y: 9, width: 30, height: 30)
        refresh.contentTintColor = AppPalette.accent
        refresh.toolTip = "刷新开播状态"
        refresh.setAccessibilityLabel("刷新开播状态")
        refresh.image = NSImage(systemSymbolName: "arrow.clockwise", accessibilityDescription: nil)
        refresh.symbolConfiguration = .init(pointSize: 13, weight: .medium)
        refresh.target = self
        refresh.action = #selector(checkNow)
        let separator = NSView(frame: NSRect(x: 16, y: 45, width: 312, height: 1))
        separator.wantsLayer = true
        separator.layer?.backgroundColor = surfaceBorder.cgColor
        root.addSubview(separator)
        scroll.drawsBackground = false
        scroll.hasVerticalScroller = true
        scroll.scrollerStyle = .overlay
        scroll.autohidesScrollers = true
        scroll.documentView = canvas
        for item in [heading, refresh, scroll, foot] { root.addSubview(item) }
    }
    @objc func checkNow() {
        guard let owner else { return }
        owner.checks.refresh(owner.library.rooms, force: true)
    }
    func render(reset: Bool = false) {
        guard let owner else { return }
        _ = view
        let checks = owner.checks
        let items = owner.library.rooms
        let live = items.filter { checks.states[$0.link.address] == .live }.count
        heading.stringValue = items.isEmpty || (checks.busy && checks.progress == 0) ? "" : "\(live) 人直播中"
        refresh.isEnabled = !items.isEmpty && !checks.busy
        if items.isEmpty {
            foot.stringValue = "选择平台并填写链接或房间号"
        } else if checks.launchFailed {
            foot.stringValue = "无法启动内置查询程序，请重新解压应用"
        } else if checks.busy {
            foot.stringValue = "正在查询开播状态  \(checks.progress) / \(checks.total)"
        } else if let time = checks.checked {
            let stamp = DateFormatter.localizedString(from: time, dateStyle: .none, timeStyle: .medium)
            foot.stringValue =
                stamp + " 更新" + (checks.states.values.contains(.unknown) ? "  ·  部分房间无法确认，请稍后刷新" : "")
        } else {
            foot.stringValue = "等待查询开播状态"
        }
        // Keep targets still during a batch. Reorder just once after the final result.
        let ordered = reset || !checks.busy ? checks.sorted(items) : rows
        if reset || (!checks.busy && rows.map(\.address) != ordered.map(\.address)) {
            rows = ordered
            badges.removeAll()
            for subview in canvas.subviews { subview.removeFromSuperview() }
            let height = CGFloat(max(1, rows.count)) * 56
            let visible = min(height, 336)
            view.setFrameSize(NSSize(width: 344, height: visible + 84))
            scroll.frame = NSRect(x: 0, y: 47, width: 344, height: visible)
            canvas.frame = NSRect(x: 0, y: 0, width: 344, height: height)
            foot.frame = NSRect(x: 16, y: visible + 55, width: 312, height: 19)
            if rows.isEmpty {
                let hint = label("选择平台，填好地址后点 ☆ 收藏", 13)
                hint.frame = NSRect(x: 16, y: 14, width: 312, height: 24)
                canvas.addSubview(hint)
            }
            for (i, item) in rows.enumerated() { addRow(item, i) }
            if reset { canvas.scroll(.zero) }
        }
        for (link, (dot, badge)) in badges {
            let status = checks.states[link] ?? .checking
            dot.configure(color: status.tint, pulse: status == .live)
            badge.stringValue = status.title
            badge.textColor = status.tint
            badge.toolTip = status == .unknown ? "网络或平台暂时未提供开播信息" : status.title
            let badgeFont = badge.font ?? NSFont.systemFont(ofSize: 12, weight: .medium)
            let textW = ceil((status.title as NSString).size(withAttributes: [.font: badgeFont]).width)
            let rightEdge: CGFloat = 290
            badge.frame.origin.x = rightEdge - textW - 2
            badge.frame.size.width = textW + 4
            dot.frame.origin.x = badge.frame.origin.x - 12
        }
    }

    func addRow(_ item: SavedRoom, _ index: Int) {
        let link = item.link
        let y = CGFloat(index) * 56
        let shade = NSView(frame: NSRect(x: 8, y: y + 2, width: 292, height: 52))
        shade.wantsLayer = true
        shade.layer?.cornerRadius = 10
        canvas.addSubview(shade)

        let name = label(item.name, 13.5, .medium)
        name.textColor = .labelColor
        name.frame = NSRect(x: 18, y: y + 7, width: 198, height: 20)

        let tag = NSTextField(labelWithString: link.platform)
        tag.font = .systemFont(ofSize: 10.5, weight: .medium)
        tag.textColor = .secondaryLabelColor
        tag.alignment = .center
        tag.wantsLayer = true
        tag.layer?.cornerRadius = 4
        tag.layer?.backgroundColor = NSColor.white.withAlphaComponent(0.075).cgColor
        let tagFont = tag.font ?? NSFont.systemFont(ofSize: 10.5, weight: .medium)
        let tagWidth = ceil((link.platform as NSString).size(withAttributes: [.font: tagFont]).width) + 10
        tag.frame = NSRect(x: 18, y: y + 30, width: tagWidth, height: 16)

        let dot = LivePulseDot(frame: NSRect(x: 242, y: y + 24, width: 7, height: 7))
        let badge = label("", 12, .medium)
        badge.frame = NSRect(x: 252, y: y + 19, width: 40, height: 18)
        badge.alignment = .right
        badges[link.address] = (dot, badge)
        for v in [name, tag, dot, badge] { canvas.addSubview(v) }

        let play = RoomButton(frame: shade.frame)
        play.hover = shade
        play.title = ""
        play.toolTip = "播放「" + item.name + "」"
        play.setAccessibilityLabel(item.name + "，" + link.platform + "，点击播放")
        play.action = #selector(selectRow(_:))

        let editHover = NSView(frame: NSRect(x: 304, y: y + 14, width: 28, height: 28))
        editHover.wantsLayer = true
        editHover.layer?.cornerRadius = 14
        canvas.addSubview(editHover)
        let edit = RoomButton(frame: editHover.frame)
        edit.hover = editHover
        edit.hoverAlpha = 0.12
        edit.title = ""
        edit.image = NSImage(systemSymbolName: "ellipsis", accessibilityDescription: "编辑收藏")
        edit.imagePosition = .imageOnly
        edit.toolTip = "改名或移除收藏"
        edit.action = #selector(editRow(_:))
        for button in [play, edit] {
            button.address = item.address
            button.isBordered = false
            button.target = self
            canvas.addSubview(button)
        }
    }
    @objc func selectRow(_ sender: RoomButton) {
        guard let owner, let link = RoomLink.parse(sender.address) else { return }
        owner.listPopover.close()
        owner.playRoom(link)
    }
    @objc func editRow(_ sender: RoomButton) {
        guard let owner, let link = RoomLink.parse(sender.address) else { return }
        owner.listPopover.close()
        owner.editRoom(link)
    }
}

extension Companion {
    @objc func showRooms() {
        if let error = library.loadError {
            libraryWarning(error)
            return
        }
        if listPopover.isShown {
            listPopover.close()
            return
        }
        roomList.owner = self
        checks.changed = { [weak self] in
            self?.roomList.render()
            self?.refreshFavoriteEditor?()
        }
        checks.refresh(library.rooms)
        roomList.render(reset: true)
        listPopover.behavior = .transient
        listPopover.contentViewController = roomList
        listPopover.contentSize = roomList.view.frame.size
        listPopover.appearance = window.appearance
        listPopover.show(relativeTo: folder.bounds, of: folder, preferredEdge: .minY)
    }
}
