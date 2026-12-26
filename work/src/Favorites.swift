import Cocoa

struct RoomLink: Equatable {
    let site: Int
    let address: String
    // Picker order and the codes used by the Python bridge must stay aligned.
    static let platforms = [
        (name: "抖音", code: "dy", base: "https://live.douyin.com/"),
        (name: "虎牙", code: "hy", base: "https://www.huya.com/"),
        (name: "斗鱼", code: "douyu", base: "https://www.douyu.com/"),
        (name: "哔哩哔哩", code: "bili", base: "https://live.bilibili.com/"),
        (name: "快手", code: "ks", base: "https://live.kuaishou.com/u/"),
    ]
    static let names = platforms.map { $0.name }
    var platform: String { Self.names[site] }
    var display: String {
        address.hasPrefix(Self.platforms[site].base) ? code : String(address.dropFirst("https://".count))
    }
    var code: String { String(address.split(separator: "/").last ?? "") }
    static func direct(site: Int, code: String) -> RoomLink {
        RoomLink(site: site, address: platforms[site].base + code)
    }
    static func validID(_ code: String, site: Int) -> Bool {
        let rule = site == 3 ? #"^[0-9]{1,19}$"# : #"^[a-zA-Z0-9_-]{1,64}$"#
        return code.range(of: rule, options: .regularExpression) != nil
    }
    private static func queryValue(_ name: String, after end: String.Index, in raw: String) -> String? {
        var cursor = end
        if cursor < raw.endIndex, raw[cursor] == "/" { cursor = raw.index(after: cursor) }
        guard cursor < raw.endIndex, raw[cursor] == "?" else { return nil }
        let tail = raw[cursor...]
        let stop =
            tail.range(of: #"[\s#，。！、；：…）】》」』)\]>]"#, options: .regularExpression)?.lowerBound
            ?? tail.endIndex
        let query = String(tail[..<stop]).replacingOccurrences(
            of: #"[.,!;]+$"#, with: "", options: .regularExpression)
        guard let components = URLComponents(string: "https://example.invalid/" + query) else { return nil }
        return components.queryItems?.first { $0.name.lowercased() == name }?.value
    }
    static func parse(_ raw: String, stored: Bool = false) -> RoomLink? {
        let pattern =
            #"(?i)(?<![a-z0-9_.@/-])(?:https?://)?(live\.douyin\.com|v\.douyin\.com|(?:www\.|m\.)?huya\.com|(?:www\.|m\.)?douyu\.com|live\.bilibili\.com|b23\.tv|(?:live|v|www|c)\.kuaishou\.com|live\.kuaishou\.cn|m\.gifshow\.com|(?:livev|v)\.m\.chenzhongtech\.com)/(?:[a-z0-9_-]+/){0,3}[a-z0-9_-]+(?=/?(?:$|[\s?#，。！、；：…）】》」』)\]>]|[.,!;](?:\s|$)))"#
        guard let range = raw.range(of: pattern, options: .regularExpression) else { return nil }
        if stored {
            // A saved address must itself be a room link, not text containing a link.
            let tail = raw[range.upperBound...]
            guard range.lowerBound == raw.startIndex,
                tail.isEmpty || tail.range(of: #"^/?(?:[?#]\S*)?$"#, options: .regularExpression) != nil
            else { return nil }
        }
        var parts = raw[range].split(separator: "/").map(String.init)
        if parts.first?.hasSuffix(":") == true { parts.removeFirst() }
        let host = parts.removeFirst().lowercased()
        guard let code = parts.last, validID(code, site: 0) else { return nil }
        let prefix = parts.dropLast().joined(separator: "/").lowercased()
        switch host {
        case "v.douyin.com", "b23.tv", "v.kuaishou.com":
            guard prefix.isEmpty else { return nil }
            let site = host == "b23.tv" ? 3 : (host == "v.kuaishou.com" ? 4 : 0)
            return RoomLink(site: site, address: "https://" + host + "/" + code + (site == 3 ? "" : "/"))
        case "live.douyin.com" where prefix.isEmpty: return direct(site: 0, code: code)
        case "huya.com", "www.huya.com", "m.huya.com":
            return prefix.isEmpty ? direct(site: 1, code: code) : nil
        case "douyu.com", "www.douyu.com", "m.douyu.com":
            if prefix == "topic", let rid = queryValue("rid", after: range.upperBound, in: raw) {
                return validID(rid, site: 2) ? direct(site: 2, code: rid) : nil
            }
            return ["", "topic", "room", "room/share", "beta"].contains(prefix)
                ? direct(site: 2, code: code) : nil
        case "live.bilibili.com":
            return ["", "blanc", "h5"].contains(prefix) && validID(code, site: 3)
                ? direct(site: 3, code: code) : nil
        case "live.kuaishou.com", "www.kuaishou.com", "live.kuaishou.cn", "c.kuaishou.com",
            "m.gifshow.com", "livev.m.chenzhongtech.com", "v.m.chenzhongtech.com":
            return ["u", "fw/live", "live", "profile"].contains(prefix) ? direct(site: 4, code: code) : nil
        default: return nil
        }
    }
}

struct SavedRoom: Codable {
    let name: String
    let address: String
    let link: RoomLink

    enum CodingKeys: String, CodingKey { case name, address }

    init(name: String, link: RoomLink, originalAddress: String? = nil) {
        self.name = name
        self.link = link
        address = originalAddress ?? link.address
    }

    init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        name = try values.decode(String.self, forKey: .name)
        address = try values.decode(String.self, forKey: .address)
        guard let parsed = RoomLink.parse(address, stored: true) else {
            throw CocoaError(.fileReadCorruptFile, userInfo: [NSLocalizedDescriptionKey: "收藏夹中有无效的直播间地址，原文件已保留。"])
        }
        link = parsed
    }
}

final class RoomLibrary {
    #if QA
        static let path = URL(fileURLWithPath: fm.currentDirectoryPath + "/work/build/qa-rooms.json")
    #else
        static let path = AppIdentity.supportDirectory.appendingPathComponent("收藏夹.json")
    #endif
    private(set) var rooms = [SavedRoom]()
    private(set) var loadError: Error?
    private let file: URL
    init(file: URL = RoomLibrary.path) {
        self.file = file
        do {
            rooms = try JSONDecoder().decode([SavedRoom].self, from: Data(contentsOf: file))
        } catch CocoaError.fileReadNoSuchFile {} catch { loadError = error }
    }
    func room(_ link: RoomLink) -> SavedRoom? { rooms.first { $0.link == link } }

    // Changes become visible only after a successful atomic write.
    func update(_ link: RoomLink, name: String?) throws {
        if let loadError { throw loadError }
        var items = rooms
        let index = items.firstIndex { $0.link == link }
        if let name {
            let clean = name.split(whereSeparator: { $0.isNewline }).joined(separator: " ")
                .trimmingCharacters(in: .whitespacesAndNewlines)
            let value = SavedRoom(
                name: clean.isEmpty ? link.platform + " " + link.code : String(clean.prefix(60)),
                link: link, originalAddress: index.map { items[$0].address })
            if let index { items[index] = value } else { items.insert(value, at: 0) }
        } else if let index {
            items.remove(at: index)
        }
        let dir = file.deletingLastPathComponent()
        try fm.createDirectory(at: dir, withIntermediateDirectories: true)
        try JSONEncoder().encode(items).write(to: file, options: [.atomic])
        rooms = items
    }
}

extension Companion {
    func roomToolbar() -> NSStackView {
        folder.title = "收藏夹"
        folder.image = NSImage(systemSymbolName: "folder.fill", accessibilityDescription: nil)
        folder.imagePosition = .imageLeading
        folder.imageHugsTitle = true
        folder.pillStyle = .subtle
        folder.fixedHeight = 28
        folder.horizontalPadding = 11
        folder.font = .systemFont(ofSize: 13, weight: .semibold)
        folder.target = self
        folder.action = #selector(showRooms)
        folder.toolTip = "选择收藏的直播间，也可以修改名称或移除收藏"
        iconButton(star, "star", "收藏直播间（⌘D）", #selector(saveRoom), size: 28)
        NotificationCenter.default.addObserver(
            self, selector: #selector(entryChanged(_:)), name: NSControl.textDidChangeNotification, object: entry)
        updateStar()
        return row([folder, stretch(NSView()), sitePicker, star, pin], 6)
    }

    @objc func focusLink() {
        if miniMode { setMiniMode(false, announce: false) }
        if immersive { revealControls() }
        setSidebar(hidden: false)
        window.makeFirstResponder(entry)
        entry.selectText(nil)
    }
    var inputText: String { entry.stringValue.trimmingCharacters(in: .whitespacesAndNewlines) }
    var selectedSite: Int { sitePicker.indexOfSelectedItem }
    private func isKuaishouHomeInput(_ text: String) -> Bool {
        text.range(
            of: #"(?i)^(?:https?://)?live\.kuaishou\.(?:com|cn)/?(?:\?.*)?$"#,
            options: .regularExpression) != nil
    }
    func syncEntryTooltip() {
        entry.toolTip =
            selectedSite == 4
            ? "输入快手 ID、直播间网址，或 live.kuaishou.com 选择当前推荐"
            : "粘贴任意支持平台的网址会自动切换平台，裸房间号按上方平台识别。"
    }

    @discardableResult
    func syncSiteForFullURL() -> Bool {
        let text = inputText
        guard !text.isEmpty else { return false }
        let detectedSite: Int?
        if let parsed = RoomLink.parse(text) {
            detectedSite = parsed.site
        } else if isKuaishouHomeInput(text) {
            detectedSite = 4
        } else {
            detectedSite = nil
        }
        guard let target = detectedSite, target != selectedSite else { return false }
        sitePicker.selectItem(at: target)
        syncEntryTooltip()
        return true
    }
    var inputLink: RoomLink? {
        let site = selectedSite
        guard RoomLink.names.indices.contains(site) else { return nil }
        guard let typed = RoomLink.parse(inputText) else {
            return RoomLink.validID(inputText, site: site) ? RoomLink.direct(site: site, code: inputText) : nil
        }
        guard typed.site == site else { return nil }
        return favoriteLink(typed)
    }

    func favoriteLink(_ link: RoomLink) -> RoomLink {
        guard currentInput == link.address, currentSite == link.site, library.room(link) == nil,
            let url, let resolved = RoomLink.parse(url.absoluteString), resolved.site == link.site
        else { return link }
        return resolved
    }

    func favoriteAuthor(_ link: RoomLink) -> String {
        if currentSite == link.site, currentInput == link.address || url?.absoluteString == link.address,
            !authorName.isEmpty
        {
            return authorName
        }
        return checks.authors[link.address] ?? ""
    }
    func showLinkError(_ message: String) {
        linkError.stringValue = message
        linkError.toolTip = message.isEmpty ? nil : message
        linkError.isHidden = message.isEmpty
        linkErrorHeight?.constant = message.isEmpty ? 0 : 24
    }
    @objc func siteChanged() {
        showLinkError("")
        syncEntryTooltip()
        updateStar()
    }
    @objc func entryChanged(_ note: Notification) {
        showLinkError("")
        syncSiteForFullURL()
        updateStar()
    }
    func updateStar() {
        let saved = inputLink.flatMap { library.room($0) }
        let title = saved.map { "编辑收藏「" + $0.name + "」" } ?? "收藏输入框中的直播间（⌘D）"
        star.image = NSImage(systemSymbolName: saved == nil ? "star" : "star.fill", accessibilityDescription: title)
        star.contentTintColor = saved == nil ? .secondaryLabelColor : .systemYellow
        star.toolTip = title
        star.setAccessibilityLabel(title)
        folder.title = library.rooms.isEmpty ? "收藏夹" : "收藏夹 (\(library.rooms.count))"
    }

    func chooseLink(_ action: @escaping (RoomLink) -> Void) {
        syncSiteForFullURL()
        guard selectedSite >= 0 else {
            showLinkError("请先选择直播平台。")
            window.makeFirstResponder(sitePicker)
            return
        }
        if let link = inputLink {
            showLinkError("")
            action(link)
            return
        }
        let text = inputText
        if text.isEmpty {
            showLinkError("请输入直播间链接或房间号。")
        } else if text.contains("://") || text.contains(".") || text.contains("/") {
            showLinkError("暂不支持该链接格式，请粘贴受支持平台的直播间网址或输入房间号。")
        } else if selectedSite == 3 {
            showLinkError("哔哩哔哩房间号仅支持数字，或直接粘贴直播间网址。")
        } else {
            showLinkError("房间号格式有误（仅支持字母、数字、下划线和连字符）。")
        }
        focusLink()
    }
    static let ksHome = "https://live.kuaishou.com/"
    @objc func start() {
        syncSiteForFullURL()
        if selectedSite == 4, isKuaishouHomeInput(inputText) {
            playRoom(RoomLink(site: 4, address: Self.ksHome))
        } else {
            chooseLink { self.playRoom($0) }
        }
    }
    func showKuaishouRooms(_ data: String) {
        guard currentSite == 4, currentInput == Self.ksHome,
            let opts = try? JSONDecoder().decode([[String]].self, from: Data(data.utf8)),
            !opts.isEmpty, opts.allSatisfy({ $0.count == 3 && RoomLink.validID($0[0], site: 4) })
        else { return }
        let current = session
        let sheet = NSAlert()
        sheet.messageText = "选择快手直播间"
        sheet.informativeText = "来自快手直播首页的公开推荐"
        let choice = ChoicePicker(frame: NSRect(x: 0, y: 0, width: 344, height: 30))
        for item in opts {
            let title = item[1] + (item[2].isEmpty ? "" : " · " + item[2])
            choice.addItem(withTitle: title)
        }
        choice.selectItem(at: 0)
        sheet.accessoryView = choice
        sheet.addButton(withTitle: "播放")
        sheet.addButton(withTitle: "取消")
        sheet.beginSheetModal(for: window) { [weak self] result in
            guard let self, self.session == current else { return }
            let idx = choice.indexOfSelectedItem
            guard result == .alertFirstButtonReturn, opts.indices.contains(idx) else {
                self.stopNow()
                return
            }
            let code = opts[idx][0]
            let link = RoomLink.direct(site: 4, code: code)
            self.currentInput = link.address
            self.entry.stringValue = code
            self.updateStar()
            self.command("chooseKS", code)
        }
    }
    @objc func saveRoom() {
        if miniMode { setMiniMode(false, announce: false) }
        if immersive { revealControls() }
        setSidebar(hidden: false)
        chooseLink { link in
            self.entry.stringValue = link.display
            self.updateStar()
            self.editRoom(link)
        }
    }

    func libraryWarning(_ error: Error) {
        let alert = NSAlert()
        alert.messageText = "无法读写本机收藏夹"
        alert.informativeText = error.localizedDescription + "\n" + RoomLibrary.path.path
        alert.beginSheetModal(for: window)
    }
    func editRoom(_ link: RoomLink) {
        guard window.attachedSheet == nil else { return }
        if let error = library.loadError {
            libraryWarning(error)
            return
        }
        let existing = library.room(link)
        let sheet = NSAlert()
        sheet.messageText = existing == nil ? "收藏直播间" : "编辑收藏"
        sheet.informativeText = link.platform + " · " + link.code
        let field = NSTextField(frame: NSRect(x: 0, y: 0, width: 290, height: 26))
        field.placeholderString = "收藏名称"
        field.setAccessibilityLabel("收藏名称")
        field.cell?.isScrollable = true
        let originalSession = session
        let defaultName = link.platform + " " + link.code
        field.stringValue = existing?.name ?? defaultName
        refreshFavoriteEditor = { [weak self, weak sheet] in
            guard let self, let sheet else { return }
            let author = self.favoriteAuthor(link)
            if existing != nil {
                sheet.informativeText = author.isEmpty ? link.platform : link.platform + " · " + author
            } else if !author.isEmpty && field.stringValue == defaultName {
                field.stringValue = author
                if field.currentEditor() != nil { field.selectText(nil) }
            }
        }
        refreshFavoriteEditor?()
        sheet.accessoryView = field
        sheet.window.initialFirstResponder = field
        sheet.addButton(withTitle: existing == nil ? "收藏" : "保存")
        sheet.addButton(withTitle: "取消").keyEquivalent = "\u{1b}"
        if existing != nil { sheet.addButton(withTitle: "移除收藏").hasDestructiveAction = true }
        sheet.beginSheetModal(for: window) { [weak self] result in
            guard let self else { return }
            self.refreshFavoriteEditor = nil
            guard result == .alertFirstButtonReturn || result == .alertThirdButtonReturn else { return }
            // Resolution can finish while the sheet is open. Never rename a different saved room.
            let target = existing == nil && self.session == originalSession ? self.favoriteLink(link) : link
            if existing == nil && self.library.room(target) != nil {
                self.notice("该直播间已收藏，可点击星标编辑。")
                return
            }
            do {
                try self.library.update(target, name: result == .alertFirstButtonReturn ? field.stringValue : nil)
                self.updateStar()
            } catch { self.libraryWarning(error) }
        }
        field.selectText(nil)
    }
}
