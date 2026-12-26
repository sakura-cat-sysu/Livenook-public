import Cocoa

// One bounded inbox per Python process. Schedule the render window before entering AppKit.
final class RoomEventInbox {
    typealias Event = [String: String]
    typealias Dispatch = (_ delayMs: Int, _ work: @escaping () -> Void) -> Void
    private let lock = NSLock()
    private var pending = [Event]()
    private var head = 0
    private let dispatch: Dispatch
    private let deliver: ([Event]) -> Void

    init(dispatch: @escaping Dispatch, deliver: @escaping ([Event]) -> Void) {
        self.dispatch = dispatch
        self.deliver = deliver
    }

    static func onMain(delayMs: Int, work: @escaping () -> Void) {
        if delayMs == 0 {
            DispatchQueue.main.async(execute: work)
        } else {
            DispatchQueue.main.asyncAfter(deadline: .now() + .milliseconds(delayMs), execute: work)
        }
    }

    func submit(_ event: Event) {
        let kind = event["kind"]
        guard kind == "msg" || kind == "chatStatus" || kind == "chatError" else {
            dispatch(0) { [deliver] in deliver([event]) }
            return
        }
        lock.lock()
        let schedule = pending.isEmpty
        if pending.count < Companion.chatReadingBufferLimit {
            pending.append(event)
        } else {
            pending[head] = event
            head = (head + 1) % pending.count
        }
        lock.unlock()
        // Connection changes keep their place in a burst, but need not wait when idle.
        if schedule { dispatch(kind == "msg" ? 50 : 0) { [self] in drain() } }
    }

    private func drain() {
        lock.lock()
        let batch = pending
        let first = head
        pending = []
        head = 0
        lock.unlock()
        deliver(first == 0 ? batch : Array(batch[first...]) + batch[..<first])
    }
}

final class ChatTextView: NSTextView {
    override func resetCursorRects() {
        discardCursorRects()
        addCursorRect(visibleRect, cursor: .arrow)
    }

    override func mouseMoved(with event: NSEvent) {
        NSCursor.arrow.set()
    }

    override func cursorUpdate(with event: NSEvent) {
        NSCursor.arrow.set()
    }
}

extension Companion {
    static let chatRetainedLimit = 500
    static let chatReadingBufferLimit = 1500

    @objc func reconnectChat() {
        guard runner?.isRunning == true else { return }
        chatNotice("正在重新连接聊天…")
        if !command("chat") { handleChatStatus("聊天重连失败") }
    }

    func handleChatStatus(_ text: String) {
        chatNotice(text)
        guard messageCount == 0 else { return }
        if text.isEmpty {
            placeholder.stringValue = "等待第一条消息"
            hint.stringValue = "聊天内容会自动滚动。"
        } else {
            placeholder.stringValue = text
            hint.stringValue = "点「重连聊天」重试，不影响视频播放。"
        }
    }

    func noChat(_ reason: String) {
        chatNotice(reason + "，可重连聊天")
        if messageCount == 0 {
            placeholder.stringValue = reason
            hint.stringValue = "点「重连聊天」重试，不影响视频播放。"
        }
    }

    func chatNotice(_ text: String) {
        if chatStatus.stringValue != text { chatStatus.stringValue = text }
        syncChatFooter()
    }

    @discardableResult
    func syncChatFooter() -> Bool {
        let hide = chatStatus.stringValue.isEmpty
        guard chatFooter.isHidden != hide else { return false }
        chatFooter.isHidden = hide
        chatBottom?.constant = hide ? -14 : -40
        return true
    }

    func setLatestVisible(_ visible: Bool) {
        let stateDiffers = latestVisible != visible
        let visibilityDiffers = latestPill.isHidden == visible
        guard stateDiffers || visibilityDiffers else { return }
        latestVisible = visible
        latestGeneration += 1
        let gen = latestGeneration
        if visible {
            latestPill.isHidden = false
            if latestPill.alphaValue < 0.05 {
                GlassMotion.springSlideIn(latestPill.layer, offsetY: -6, stiffness: 360, damping: 24)
            }
            GlassMotion.animate(GlassMotion.quick, timing: GlassMotion.easeOut) {
                latestPill.animator().alphaValue = 1
            }
        } else {
            GlassMotion.animate(
                GlassMotion.quick, timing: GlassMotion.easeIn,
                {
                    latestPill.animator().alphaValue = 0
                },
                completion: { [weak self] in
                    guard let self, self.latestGeneration == gen, !self.latestVisible else { return }
                    self.latestPill.isHidden = true
                })
        }
    }

    func pinnedToBottom() -> Bool {
        return chat.bounds.maxY - scroll.contentView.documentVisibleRect.maxY <= 19
    }

    private func removeLeadingRows(count overflow: Int, in store: NSTextStorage) {
        guard overflow > 0 else { return }
        let removeCount = min(overflow, rowLengths.count)
        guard removeCount > 0 else { return }
        var length = rowLengths.prefix(removeCount).reduce(0, +)
        let hasRemaining = rowLengths.count > removeCount
        if hasRemaining && length < store.length {
            // Drop the leading newline separator of the new first row so no blank line appears at the top.
            length += 1
        }
        store.deleteCharacters(in: NSRange(location: 0, length: min(length, store.length)))
        rowLengths.removeFirst(removeCount)
        if hasRemaining && !rowLengths.isEmpty { rowLengths[0] = max(0, rowLengths[0] - 1) }
    }

    private func trimRetainedRows(to limit: Int) {
        guard let store = chat.textStorage else { return }
        let overflow = max(0, rowLengths.count - limit)
        guard overflow > 0 else { return }
        store.beginEditing()
        removeLeadingRows(count: overflow, in: store)
        store.endEditing()
    }

    @objc func scrollChanged() {
        let clipSize = scroll.contentView.bounds.size
        let sizeChanged =
            lastChatViewportSize != .zero
            && (abs(clipSize.width - lastChatViewportSize.width) > 0.5
                || abs(clipSize.height - lastChatViewportSize.height) > 0.5)
        lastChatViewportSize = clipSize
        // A taller or hidden viewport can temporarily reach the bottom without a user scroll.
        guard !adding, !sizeChanged, !sideHidden, clipSize.width > 1 else { return }
        if pinnedToBottom() && chat.selectedRange().length == 0 {
            chatFollowsBottom = true
            chatReadingY = nil
            let needsTrim = rowLengths.count > Self.chatRetainedLimit
            adding = true
            defer { adding = false }
            unread = 0
            setLatestVisible(false)
            syncChatFooter()
            if needsTrim {
                trimRetainedRows(to: Self.chatRetainedLimit)
                if let box = chat.textContainer { chat.layoutManager?.ensureLayout(for: box) }
                chat.scrollToEndOfDocument(nil)
            }
        } else {
            chatFollowsBottom = false
            chatReadingY = scroll.contentView.bounds.minY
        }
    }

    func preserveChatReading() {
        if !sideHidden && (!chatFollowsBottom || chat.selectedRange().length > 0) {
            chatFollowsBottom = false
            if chatReadingY == nil { chatReadingY = scroll.contentView.bounds.minY }
        }
    }

    func restoreChatPosition() {
        guard !sideHidden, !adding, messageCount > 0 else { return }
        preserveChatReading()
        if chatFollowsBottom {
            showLatest()
        } else if let chatReadingY {
            adding = true
            defer { adding = false }
            restoreReadingY(chatReadingY)
        }
    }

    private func restoreReadingY(_ y: CGFloat) {
        let clip = scroll.contentView
        let target = min(max(0, chat.bounds.height - clip.bounds.height), max(0, y))
        if abs(clip.bounds.minY - target) > 0.5 {
            clip.setBoundsOrigin(NSPoint(x: clip.bounds.minX, y: target))
            scroll.reflectScrolledClipView(clip)
        }
    }

    @objc func showLatest() {
        let wasAdding = adding
        adding = true
        defer { adding = wasAdding }
        chatFollowsBottom = true
        chatReadingY = nil
        if chat.selectedRange().length > 0 {
            chat.setSelectedRange(NSRange(location: chat.string.utf16.count, length: 0))
        }
        if rowLengths.count > Self.chatRetainedLimit {
            trimRetainedRows(to: Self.chatRetainedLimit)
        }
        setLatestVisible(false)
        unread = 0
        if syncChatFooter() { aside.layoutSubtreeIfNeeded() }
        if let box = chat.textContainer { chat.layoutManager?.ensureLayout(for: box) }
        chat.scrollToEndOfDocument(nil)
        lastChatViewportSize = scroll.contentView.bounds.size
    }

    func appendBatch(_ messages: [[String]]) {
        guard let store = chat.textStorage else { return }
        let valid: [(String, String)] = messages.compactMap { msg in
            guard msg.count == 2 else { return nil }
            let name = String(msg[0].prefix(64)).trimmingCharacters(in: .whitespacesAndNewlines)
            let text = String(msg[1].prefix(700)).trimmingCharacters(in: .whitespacesAndNewlines)
            return text.isEmpty ? nil : (name, text)
        }
        guard !valid.isEmpty else { return }

        let pinned = messageCount == 0 || (chatFollowsBottom && chat.selectedRange().length == 0)
        let before = messageCount
        let clip = scroll.contentView
        let savedOrigin = NSPoint(x: clip.bounds.minX, y: chatReadingY ?? clip.bounds.minY)
        let savedSelection = chat.selectedRange()

        adding = true
        defer { adding = false }

        // Defer top trimming while scrolled up (up to a higher buffer cap) so reading never jitters.
        let activeLimit = pinned ? Self.chatRetainedLimit : Self.chatReadingBufferLimit
        let overflow = max(0, rowLengths.count + valid.count - activeLimit)
        let oldOverflow = min(overflow, rowLengths.count)
        let oldBaseDeleted = oldOverflow > 0 ? rowLengths.prefix(oldOverflow).reduce(0, +) : 0
        let dropLeadingNewline = oldOverflow > 0 && rowLengths.count + valid.count > oldOverflow
        let deletedLength = oldBaseDeleted + (dropLeadingNewline ? 1 : 0)

        var anchorChar: Int?
        var viewportDelta: CGFloat = 0
        if !pinned && deletedLength > 0 && store.length > 0,
            let layout = chat.layoutManager, let container = chat.textContainer
        {
            layout.ensureLayout(for: container)
            let originInContainer = NSPoint(
                x: max(0, savedOrigin.x - chat.textContainerOrigin.x),
                y: max(0, savedOrigin.y - chat.textContainerOrigin.y))
            let visibleChar = layout.characterIndex(
                for: originInContainer, in: container, fractionOfDistanceBetweenInsertionPoints: nil)
            let targetChar = max(deletedLength, min(visibleChar, store.length - 1))
            if visibleChar >= deletedLength && targetChar < store.length {
                let glyph = layout.glyphIndexForCharacter(at: targetChar)
                let anchorYBefore = layout.lineFragmentRect(forGlyphAt: glyph, effectiveRange: nil).minY
                anchorChar = targetChar
                viewportDelta = savedOrigin.y - anchorYBefore
            }
        }

        let style = NSMutableParagraphStyle()
        style.paragraphSpacing = 8
        style.lineSpacing = 3
        style.lineBreakMode = .byWordWrapping
        let colors: [NSColor] = [
            AppPalette.accent, .systemBlue, .systemOrange, .systemPink, .systemIndigo, .systemCyan, .systemPurple,
        ]

        store.beginEditing()
        for (name, text) in valid {
            let hash = name.utf8.reduce(0) { ($0 * 31 + Int($1)) % colors.count }
            let color = colors[hash].blended(withFraction: 0.28, of: .white) ?? AppPalette.accent
            let title = name.isEmpty ? "观众" : name
            let prefix = store.length > 0 ? "\n" : ""
            let line = NSMutableAttributedString(
                string: prefix + title + "  ",
                attributes: [.foregroundColor: color, .font: NSFont.systemFont(ofSize: 13.5, weight: .semibold)])
            line.append(
                NSAttributedString(
                    string: text,
                    attributes: [.foregroundColor: NSColor.labelColor, .font: NSFont.systemFont(ofSize: 14)]))
            line.addAttribute(.paragraphStyle, value: style, range: NSRange(location: 0, length: line.length))
            store.append(line)
            messageCount += 1
            rowLengths.append(line.length)
        }
        if overflow > 0 { removeLeadingRows(count: overflow, in: store) }
        store.endEditing()
        feedDanmaku(valid.map(\.1))

        blank.isHidden = true
        scroll.isHidden = false
        if !chatStatus.stringValue.isEmpty { chatStatus.stringValue = "" }
        if pinned {
            showLatest()
            return
        }

        chatFollowsBottom = false
        unread += messageCount - before
        latest.title = "↓  \(unread) 条新消息"
        setLatestVisible(true)
        if syncChatFooter() { aside.layoutSubtreeIfNeeded() }
        if let container = chat.textContainer { chat.layoutManager?.ensureLayout(for: container) }

        if deletedLength > 0 {
            if savedSelection.length > 0 && savedSelection.location >= deletedLength {
                let shifted = NSRange(
                    location: savedSelection.location - deletedLength, length: savedSelection.length)
                if NSMaxRange(shifted) <= store.length { chat.setSelectedRange(shifted) }
            }
            if let layout = chat.layoutManager {
                if let anchorChar, store.length > 0 {
                    let newChar = min(max(0, anchorChar - deletedLength), store.length - 1)
                    let newGlyph = layout.glyphIndexForCharacter(at: newChar)
                    let anchorYAfter = layout.lineFragmentRect(forGlyphAt: newGlyph, effectiveRange: nil).minY
                    chatReadingY = max(0, anchorYAfter + viewportDelta)
                } else {
                    chatReadingY = 0
                }
            }
        } else {
            chatReadingY = savedOrigin.y
        }
        restoreReadingY(chatReadingY ?? 0)
    }
}
