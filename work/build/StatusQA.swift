#if QA
import Cocoa
extension Companion {
    // Exercise the real input controls against the cases consumed by RoomLinkTests.cs.
    private func checkSharedRoomLinks() throws {
        struct Cases: Decodable {
            struct Input: Decodable {
                let input: String
                let selectedSite: Int
            }
            struct Valid: Decodable {
                let label, input: String
                let selectedSite, expectedSite: Int
                let expectedAddress, expectedCode, expectedDisplay: String
            }
            let validCases: [Valid]
            let invalidCases, kuaishouHomeCases: [Input]
        }
        let file = URL(fileURLWithPath: "windows/Tests/Fixtures/room-links.json")
        let cases = try JSONDecoder().decode(Cases.self, from: Data(contentsOf: file))
        precondition(!cases.validCases.isEmpty && !cases.invalidCases.isEmpty && !cases.kuaishouHomeCases.isEmpty)
        let oldSite = selectedSite
        let oldText = entry.stringValue
        defer {
            sitePicker.selectItem(at: oldSite)
            entry.stringValue = oldText
            siteChanged()
        }

        func enter(_ text: String, site: Int) {
            sitePicker.selectItem(at: site)
            entry.stringValue = text
            syncSiteForFullURL()
        }
        for item in cases.validCases {
            enter(item.input, site: item.selectedSite)
            let link = inputLink
            precondition(selectedSite == item.expectedSite && link?.site == item.expectedSite, item.label)
            precondition(link?.address == item.expectedAddress && link?.code == item.expectedCode, item.label)
            precondition(link?.display == item.expectedDisplay, item.label)
        }
        for item in cases.invalidCases {
            enter(item.input, site: item.selectedSite)
            precondition(selectedSite == item.selectedSite && inputLink == nil)
        }
        for item in cases.kuaishouHomeCases {
            enter(item.input, site: item.selectedSite)
            precondition(selectedSite == 4 && inputLink == nil)
        }
        print(
            "Shared link cases passed:", cases.validCases.count, "valid,", cases.invalidCases.count,
            "invalid,", cases.kuaishouHomeCases.count, "home")
    }

    private func checkPlaybackRecovery() {
        let first = String(repeating: "a", count: 24)
        let second = String(repeating: "b", count: 24)
        defer {
            recovery = PlaybackRecovery()
            endTime = 0
            awaitingFrame = false
            directPlayback = false
        }
        func sample(
            _ bytes: Int32, pictures: Int32 = 1, time: Int64 = 100, buffered: Int32 = 0,
            error: Bool = false, eof: Bool = false
        ) -> Playback.Stats {
            Playback.Stats(
                width: pictures > 0 ? 640 : 0, height: pictures > 0 ? 360 : 0, error: error, time: time,
                ended: eof, received: bytes, buffered: buffered, pictures: pictures)
        }
        func poll(_ t: Double, _ stat: Playback.Stats, running: Bool = true) -> PlaybackRecovery.Action {
            decoderAction(stat, now: t, running: running)
        }

        recovery.begin(pipe: first, sourceTime: 0, now: 0)
        precondition(poll(0, sample(100)) == .none)
        precondition(poll(14, sample(100)) == .none)
        endTime = 15000
        precondition(poll(15, sample(100, time: 15000)) == .reopenLive)
        recovery.begin(pipe: second, sourceTime: endTime, now: 16)
        precondition(poll(16, sample(100)) == .none)
        precondition(poll(29, sample(200)) == .replaceSource(second))
        recovery.begin(pipe: first, sourceTime: endTime, now: 30)
        precondition(poll(30, sample(100)) == .none)
        precondition(poll(43, sample(200)) == .exhausted)
        precondition(poll(44, sample(300)) == .none)
        precondition(poll(61, sample(400, pictures: 800, time: 31000)) == .none)
        precondition(poll(74, sample(500, pictures: 800, time: 44000)) == .reopenLive)

        recovery = PlaybackRecovery()
        recovery.begin(pipe: first, sourceTime: endTime, now: 0)
        awaitingFrame = true
        precondition(poll(12, sample(0, pictures: 0)) == .slow)
        precondition(poll(17, sample(0, pictures: 0)) == .none)
        precondition(poll(18, sample(0, pictures: 0, buffered: 256)) == .reopenLive)
        awaitingFrame = false

        recovery = PlaybackRecovery()
        recovery.begin(pipe: second, sourceTime: endTime, now: 0)
        precondition(poll(0, sample(100)) == .none)
        paused = true
        precondition(poll(20, sample(200)) == .none)
        paused = false
        followingLive = false
        precondition(poll(40, sample(300)) == .none)
        followingLive = true
        scale.isTrackingDrag = true
        precondition(poll(60, sample(400)) == .none)
        scale.isTrackingDrag = false
        ended = true
        precondition(poll(80, sample(500)) == .none)
        ended = false
        pending = true
        precondition(poll(100, sample(600)) == .none)
        pending = false
        statusTime = 121
        precondition(poll(120, sample(700)) == .none)
        statusTime = 0
        precondition(poll(140, sample(800), running: false) == .none)
        directPlayback = true
        precondition(poll(160, sample(900, buffered: 128, eof: true)) == .none)
        precondition(poll(161, sample(910)) == .none)
        precondition(poll(174, sample(910, buffered: 128)) == .replaceSource(second))

        recovery = PlaybackRecovery()
        recovery.begin(pipe: first, sourceTime: endTime, now: 0)
        precondition(poll(0, sample(100)) == .none)
        var filling = sample(200, buffered: 100)
        filling.refilling = true
        precondition(poll(14, filling) == .none)
        precondition(poll(15, sample(300)) == .none)
        precondition(poll(27, sample(400)) == .replaceSource(first))

        recovery = PlaybackRecovery()
        recovery.begin(pipe: first, sourceTime: endTime, now: 0)
        precondition(poll(1, sample(0, error: true)) == .failed)
        precondition(poll(2, sample(128, error: true)) == .replaceSource(first))
        print("Live decoder recovery, retry budget, first frame and user interaction guards passed")
    }

    private func checkIncrementalQuality() {
        let savedAuthor = authorName
        let savedHeading = roomHeading
        let savedChange = quality.onChange
        let savedAction = quality.onAction
        defer {
            authorName = savedAuthor
            roomHeading = savedHeading
            syncHeading()
            quality.onChange = savedChange
            quality.onAction = savedAction
        }
        receive(["kind": "info", "name": "测试主播", "title": "测试标题"])
        receive(["kind": "info", "name": "", "title": ""])
        precondition(authorName == "测试主播" && roomHeading == "测试主播  ·  测试标题")
        receive(["kind": "info", "name": "", "title": "新标题"])
        precondition(roomHeading == "测试主播  ·  新标题")

        var menu = ["kind": "quality", "busy": "0", "loggedIn": "0", "selected": "400"]
        menu["options"] = #"[["400","蓝光"]]"#
        receive(menu)
        precondition(quality.single && !quality.isEnabled && !pending && reloadButton.isEnabled)
        menu["options"] = #"[["400","蓝光"],["250","超清"]]"#
        receive(menu)
        quality.showChoices()
        let openPanel = quality.panel
        menu["options"] = #"[["10000","原画"],["400","蓝光"],["250","超清"]]"#
        menu["locked"] = #"["10000"]"#
        receive(menu)
        precondition(openPanel != nil && quality.panel === openPanel && qualityKeys == ["400", "250"])
        quality.dismiss()
        precondition(qualityKeys == ["10000", "400", "250"] && selectedQualityKey == "400")
        precondition(quality.actionIndices == [0] && deferredQuality == nil)

        var chosen: String?
        quality.onAction = { [unowned self] index in chosen = self.qualityKeys[index] }
        quality.showChoices()
        menu["options"] = #"[["20000","超高清"],["10000","原画"],["400","蓝光"],["250","超清"]]"#
        menu["locked"] = #"["20000","10000"]"#
        receive(menu)
        quality.choose(0)
        precondition(chosen == "10000" && quality.actionIndices == [0, 1] && selectedQualityKey == "400")

        quality.onChange = { [unowned self] in chosen = self.selectedQualityKey }
        quality.showChoices()
        receive(menu)
        quality.choose(3)
        precondition(chosen == "250" && selectedQualityKey == "250" && deferredQuality == nil)
        menu["selected"] = "250"
        quality.showChoices()
        receive(menu)
        precondition(deferredQuality != nil)
        menu["busy"] = "1"
        receive(menu)
        precondition(pending && !quality.isEnabled && quality.panel == nil && deferredQuality == nil)
        print("Incremental quality, stable picker actions and room metadata passed")
    }

    func snap(_ v:NSView, _ file:String, backdrop:NSColor? = nil) {
        v.layoutSubtreeIfNeeded()
        let prevWants = v.wantsLayer
        let prevBg = v.layer?.backgroundColor
        let prevRadius = v.layer?.cornerRadius ?? 0
        if let backdrop {
            v.wantsLayer = true
            v.layer?.backgroundColor = backdrop.cgColor
            v.layer?.cornerRadius = 14
        }
        guard let rep=v.bitmapImageRepForCachingDisplay(in:v.bounds) else { return }
        v.cacheDisplay(in:v.bounds,to:rep)
        if backdrop != nil {
            v.layer?.backgroundColor = prevBg
            v.layer?.cornerRadius = prevRadius
            v.wantsLayer = prevWants
        }
        try! rep.representation(using:.png,properties:[:])!.write(to:URL(fileURLWithPath:fm.currentDirectoryPath+"/work/build/"+file+".png"))
    }
    func testRun() {
        let bundle = Bundle.main
        precondition(bundle.bundleIdentifier == "local.sakura.livenook.testrooms")
        precondition(bundle.object(forInfoDictionaryKey: "CFBundleName") as? String == "Livenook")
        precondition(bundle.executableURL?.lastPathComponent == "Livenook")
        precondition(bundle.url(forResource: "AppIcon", withExtension: "icns") != nil)
        precondition(AppIdentity.name == "Livenook" && window.title == AppIdentity.name)
        precondition(heading.stringValue == AppIdentity.name && roomHeading == AppIdentity.name)
        precondition(volume.trackFillColor == AppPalette.accent && miniVolume.trackFillColor == AppPalette.accent)
        precondition(Broadcast.live.tint == AppPalette.accent && Broadcast.replay.tint == .systemOrange)
        let pipe = Pipe()
        let payload = Data("{\"kind\":\"聊天\"}\nbad line\n{\"kind\":\"time\"}\n".utf8)
        try! pipe.fileHandleForWriting.write(contentsOf:payload)
        precondition(fifoBufferedBytes(pipe.fileHandleForReading.fileDescriptor) == payload.count)
        try! pipe.fileHandleForWriting.close()
        var kinds = [String]()
        PythonBridge.readLines([String:String].self, from:pipe) { if let kind = $0["kind"] {kinds.append(kind)} }
        precondition(kinds == ["聊天","time"])
        muted=true
        decoder.sound(0,true)
        let root=window.contentView!
        root.layoutSubtreeIfNeeded()
        let dy=RoomLink.direct(site:0,code:"539114694446")
        let hy=RoomLink.direct(site:1,code:"660006")
        let d2=RoomLink.direct(site:0,code:"BinBin110")
        let h2=RoomLink.direct(site:1,code:"998")
        for saved in library.rooms {try! library.update(RoomLink.parse(saved.address)!,name:nil)}
        try! library.update(hy,name:"游戏直播")
        try! library.update(dy,name:"示例直播间")
        entry.stringValue=dy.display
        updateStar()
        precondition(selectedSite==0 && inputLink==dy)
        if CommandLine.arguments.count == 1 {
            MediaInputQA.run()
            checkPlaybackRecovery()
            try! checkInteractions()
            do {
                try checkSharedRoomLinks()
            } catch {
                preconditionFailure("Cannot read shared room link fixtures: \(error)")
            }
        }
        var called=false
        for i in 0..<5 {
            sitePicker.selectItem(at:i)
            siteChanged()
            precondition((entry.toolTip?.contains("快手") == true) == (i == 4))
            entry.stringValue="123456"
            let link=RoomLink.direct(site:i,code:"123456")
            precondition(inputLink==link)
            entry.stringValue="分享 "+link.address+"?ref=example"
            precondition(inputLink==link)
            // Full URL auto-switches platform even when sitePicker was on another platform.
            sitePicker.selectItem(at:(i+1)%5)
            var matched: RoomLink?
            chooseLink { matched = $0 }
            precondition(matched == link && selectedSite == i)
            try! library.update(link,name:RoomLink.names[i])
            precondition(RoomLibrary().room(link)?.name==link.platform)
            try! library.update(link,name:nil)
        }
        // Invalid URL must not invoke chooseLink; bare ID stays on the currently selected platform.
        sitePicker.selectItem(at: 3)
        entry.stringValue = "https://evilhuya.com/123"
        called = false
        chooseLink { _ in called = true }
        precondition(!called && selectedSite == 3)
        entry.stringValue = "654321"
        entryChanged(Notification(name: NSControl.textDidChangeNotification))
        precondition(selectedSite == 3 && inputLink == RoomLink.direct(site: 3, code: "654321"))
        precondition(RoomLink.parse("https://b23.tv/test")?.site==3)
        precondition(RoomLink.parse("https://v.kuaishou.com/Test/")?.site==4)
        precondition(RoomLink.parse("https://live.kuaishou.com/u/xyz")?.code=="xyz")
        precondition(RoomLink.parse("https://live.kuaishou.cn/u/xyz")==RoomLink.direct(site:4,code:"xyz"))
        precondition(RoomLink.parse("https://c.kuaishou.com/fw/live/xyz?ref=1")==RoomLink.direct(site:4,code:"xyz"))
        precondition(RoomLink.parse("https://livev.m.chenzhongtech.com/fw/live/xyz")==RoomLink.direct(site:4,code:"xyz"))
        precondition(RoomLink.parse("https://m.douyu.com/288016")?.site==2)
        precondition(RoomLink.parse("https://www.douyu.com/topic/LPL?rid=288016&dyshid=1")==RoomLink.direct(site:2,code:"288016"))
        precondition(RoomLink.parse("https://www.douyu.com/topic/288016")==RoomLink.direct(site:2,code:"288016"))
        precondition(RoomLink.parse("https://www.douyu.com/beta/288016")==RoomLink.direct(site:2,code:"288016"))
        precondition(RoomLink.parse("https://m.douyu.com/room/share/288016")==RoomLink.direct(site:2,code:"288016"))
        precondition(RoomLink.parse("https://www.douyu.com/topic/LPL?rid=bad/id")==nil)
        precondition(RoomLink.parse("https://evilhuya.com/123")==nil)
        sitePicker.selectItem(at:1)
        entry.stringValue="new"
        entryChanged(Notification(name:NSControl.textDidChangeNotification))
        precondition(selectedSite==1)
        notice("")
        sitePicker.selectItem(at:0)
        entry.stringValue=dy.display
        updateStar()
        print("five sites, favorite round trip, default Douyin, mismatch, short URL handling passed")
        fflush(stdout)
        if CommandLine.arguments.count==3,let site=Int(CommandLine.arguments[1]) {
            let rid=CommandLine.arguments[2]
            sitePicker.selectItem(at:site)
            siteChanged()
            entry.stringValue=rid
            start()
            var beforeSwitch:UUID?
            var secs=0
            Timer.scheduledTimer(withTimeInterval:1,repeats:true) {timer in
                secs+=1
                if let sheet=self.window.attachedSheet,site==4, self.currentInput==Self.ksHome {
                    print("KS public room picker shown")
                    self.window.endSheet(sheet,returnCode:.alertFirstButtonReturn)
                }
                let ready=self.activeMedia && !self.awaitingFrame && self.decoder.view.subviews.count>0
                if site==3 && rid=="6" && ready && secs>=5 && beforeSwitch==nil && self.quality.isEnabled && self.qualityKeys.count>1 {
                    print("switch",self.quality.title,"to",self.quality.itemTitles[1])
                    beforeSwitch=self.mediaID
                    self.quality.choose(1)
                }
                if secs%5==0 {
                    print("live",secs,self.currentSite,self.quality.itemTitles,ready,self.messageCount,self.chatStatus.stringValue)
                    fflush(stdout)
                }
                if site==0 && secs==22 && self.messageCount>0 {
                    print("reconnecting",self.messageCount)
                    self.reconnectChat()
                }
                if secs>=25 {
                    print("done",ready,self.messageCount,self.quality.itemTitles,self.source.stringValue,self.currentInput)
                    fflush(stdout)
                    timer.invalidate()
                    self.stopNow()
                    NSApp.terminate(nil)
                }
            }
            return
        }
        if CommandLine.arguments.last=="live" {
            showRooms()
            let initial=session
            var secs=0
            var refreshed=false
            Timer.scheduledTimer(withTimeInterval:1,repeats:true) {timer in
                secs+=1
                if !self.checks.busy || secs>35 {
                    print("status",self.checks.states,"shown",self.listPopover.isShown,"refresh enabled", self.roomList.refresh.isEnabled,"unchanged",self.session==initial)
                    fflush(stdout)
                    if !refreshed && secs<30 {
                        self.roomList.refresh.performClick(nil)
                        refreshed=true
                    } else {
                        self.listPopover.close()
                        timer.invalidate()
                        NSApp.terminate(nil)
                    }
                }
            }
            return
        }
        if CommandLine.arguments.last=="cursor" {
            window.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps:true)
            DispatchQueue.main.asyncAfter(deadline:.now()+0.45) {
                self.setImmersive(true)
                let center=NSPoint(x:self.stage.bounds.midX,y:self.stage.bounds.midY)
                let interval=self.idleTimer?.fireDate.timeIntervalSinceNow ?? 0
                print("interval",interval,"key",self.window.isKeyWindow,"active",NSApp.isActive)
                precondition(interval>2.2 && interval<=2.51)
                self.hideIdleControls(at:center)
                print("cursor hidden",self.idleCursorHidden)
                let hidden=self.idleCursorHidden
                let move=NSEvent.mouseEvent(with:.mouseMoved,location:center,modifierFlags:[],timestamp:ProcessInfo.processInfo.systemUptime,windowNumber:self.window.windowNumber,context:nil,eventNumber:8,clickCount:0,pressure:0)!
                NSApp.sendEvent(move)
                precondition(!self.idleCursorHidden && !self.upperShade.isHidden)
                self.hideIdleControls(at:center)
                self.windowDidResignKey(Notification(name:NSWindow.didResignKeyNotification))
                precondition(!self.idleCursorHidden && self.idleTimer==nil)
                self.windowDidBecomeKey(Notification(name:NSWindow.didBecomeKeyNotification))
                self.hideIdleControls(at:center)
                self.applicationWillResignActive(Notification(name:NSApplication.willResignActiveNotification))
                precondition(!self.idleCursorHidden && self.idleTimer==nil)
                self.windowDidBecomeKey(Notification(name:NSWindow.didBecomeKeyNotification))
                self.toggleSidebar()
                root.layoutSubtreeIfNeeded()
                self.hideIdleControls(at:NSPoint(x:root.bounds.width-100,y:center.y))
                precondition(!self.idleCursorHidden)
                self.toggleSidebar()
                root.layoutSubtreeIfNeeded()
                self.hideIdleControls(at:center)
                self.setImmersive(false)
                precondition(!self.idleCursorHidden && self.idleTimer==nil)
                print("move, resign key, sidebar and exit restored",hidden)
                fflush(stdout)
                NSApp.terminate(nil)
            }
            return
        }
        for hidden in [true,false] {
            setSidebar(hidden:hidden)
            setImmersive(true)
            precondition(aside.isHidden && stage.bounds.size==root.bounds.size && decoder.view.bounds.size==root.bounds.size)
            let center=NSPoint(x:stage.bounds.midX,y:stage.bounds.midY)
            hideIdleControls(at:center)
            precondition(controls.allSatisfy{$0.isHidden} && upperShade.isHidden)
            let move=NSEvent.mouseEvent(with:.mouseMoved,location:center,modifierFlags:[],timestamp:ProcessInfo.processInfo.systemUptime,windowNumber:window.windowNumber,context:nil,eventNumber:8,clickCount:0,pressure:0)!
            NSApp.sendEvent(move)
            precondition(!upperShade.isHidden && controls.allSatisfy{!$0.isHidden})
            scale.isTrackingDrag=true
            hideIdleControls(at:center)
            precondition(!upperShade.isHidden)
            scale.isTrackingDrag=false
            for v in [sideButton,scale,volume] {
                let p=v.convert(NSPoint(x:v.bounds.midX,y:v.bounds.midY),to:nil)
                hideIdleControls(at:p)
                precondition(!upperShade.isHidden)
                let found=root.hitTest(p)
                print("hit",type(of:v),found === v,found?.isDescendant(of:v) ?? false, String(describing:found.map{type(of:$0)}),p)
                if v===volume {print("volume",volume.bounds,lowerShade.frame,volume.isEnabled)}
                fflush(stdout)
            }
            // Empty gap between top titlePill and windowActionsPill must NOT block fullscreen auto-hide.
            let titleInWin = titlePill.convert(titlePill.bounds, to: nil)
            let actionsInWin = windowActionsPill.convert(windowActionsPill.bounds, to: nil)
            let topGap = NSPoint(x: (titleInWin.maxX + actionsInWin.minX) * 0.5, y: titleInWin.midY)
            hideIdleControls(at: topGap)
            precondition(upperShade.isHidden && controls.allSatisfy { $0.isHidden })
            stage.pointerMoved?()
            precondition(!upperShade.isHidden && controls.allSatisfy { !$0.isHidden })
            hideIdleControls(at: NSPoint(x: titleInWin.midX, y: titleInWin.midY))
            precondition(!upperShade.isHidden)
            sideButton.performClick(nil)
            root.layoutSubtreeIfNeeded()
            precondition(immersive && !aside.isHidden && stage.bounds.width==root.bounds.width-372)
            // Moving mouse into the right sidebar in fullscreen must hide the video HUD immediately.
            let fsSide = NSEvent.mouseEvent(with:.mouseMoved,location:NSPoint(x:root.bounds.width-60,y:center.y),modifierFlags:[],timestamp:ProcessInfo.processInfo.systemUptime,windowNumber:window.windowNumber,context:nil,eventNumber:10,clickCount:0,pressure:0)!
            NSApp.sendEvent(fsSide)
            precondition(upperShade.isHidden && controls.allSatisfy{$0.isHidden} && !idleCursorHidden)
            NSApp.sendEvent(move)
            precondition(!upperShade.isHidden && controls.allSatisfy{!$0.isHidden})
            sideButton.performClick(nil)
            precondition(immersive && aside.isHidden)
            setImmersive(false)
            precondition(aside.isHidden==hidden && idleTimer==nil)
            stage.pointerChanged?(true)
            precondition(controls.allSatisfy{!$0.isHidden} && !upperShade.isHidden)
            let prior=decoder.view.bounds
            stage.pointerChanged?(false)
            root.layoutSubtreeIfNeeded()
            precondition(controls.allSatisfy{$0.isHidden} && lowerShade.isHidden && decoder.view.bounds==prior)
            NSApp.sendEvent(move)
            precondition(!upperShade.isHidden && controls.allSatisfy{!$0.isHidden})
            if !hidden {
                let side=NSEvent.mouseEvent(with:.mouseMoved,location:NSPoint(x:root.bounds.width-60,y:center.y),modifierFlags:[],timestamp:ProcessInfo.processInfo.systemUptime,windowNumber:window.windowNumber,context:nil,eventNumber:9,clickCount:0,pressure:0)!
                NSApp.sendEvent(side)
                precondition(upperShade.isHidden && controls.allSatisfy{$0.isHidden})
            }
        }
        try! library.update(d2,name:"晚间游戏")
        try! library.update(h2,name:"赛事频道")
        updateStar()
        checks.states=[dy.address:.live,hy.address:.offline,h2.address:.replay,d2.address:.live]
        checks.checked=Date()
        showRooms()
        precondition(roomList.rows.map(\.address)==[d2.address,dy.address,h2.address,hy.address])
        precondition(roomList.refresh.title.isEmpty && roomList.refresh.image != nil)
        precondition(roomList.heading.stringValue=="2 人直播中" && !roomList.foot.stringValue.contains("优先显示"))
        print("ordered",roomList.rows.map{$0.name},roomList.view.bounds,roomList.refresh.isEnabled)
        fflush(stdout)
        DispatchQueue.main.asyncAfter(deadline:.now()+0.5) {
            self.snap(self.roomList.view,"favorites", backdrop: NSColor(srgbRed: 0.10, green: 0.11, blue: 0.13, alpha: 1))
            self.listPopover.close()
            try! self.library.update(d2,name:nil)
            try! self.library.update(h2,name:nil)
            self.updateStar()
            self.demo()
        }
    }
    func demo(){
        precondition(source.stringValue=="实时聊天")
        retryChat.isEnabled=true
        external.isEnabled=true
        entry.stringValue="539114694446"
        quality.removeAllItems()
        quality.addItems(withTitles:["原画","蓝光","超清","高清","标清"])
        quality.isEnabled=true
        reloadButton.isEnabled=true
        volume.integerValue=73
        volumeChanged()
        toggleMute()
        precondition(muted && volume.integerValue==0)
        toggleMute()
        precondition(!muted && volume.integerValue==73)
        toggleMute()
        volume.integerValue=42
        volumeChanged()
        precondition(!muted)
        volume.integerValue=0
        volumeChanged()
        toggleMute()
        precondition(volume.integerValue==42 && !muted)
        volume.integerValue=65
        volumeChanged()
        pauseButton.isEnabled=true
        lastDecoded=1234
        for end in [1800,4200,4600,8700,13000,61000] {
            timeline(["first":"0","last":String(end),"current":"2100"])
            precondition(scale.doubleValue==1 && currentTime==end)
        }
        scale.isTrackingDrag=true
        scale.doubleValue=0.4
        timeline(["first":"0","last":"64000","current":"3000"])
        precondition(scale.doubleValue==0.4 && endTime==61000)
        scale.isTrackingDrag=false
        didSeek()
        precondition(!followingLive && currentTime==24400 && danmaku.isHidden)
        statusTime=0
        lastDecoded=26000
        timeline(["first":"0","last":"65000","current":"28000"])
        precondition(abs(scale.doubleValue-0.4)<0.0001)
        togglePause()
        timeline(["first":"0","last":"70000","current":"30000"])
        precondition(currentTime==26000)
        togglePause()
        toLive()
        precondition(followingLive && scale.doubleValue==1 && !danmaku.isHidden)
        statusTime=0
        // Verify keyboard stepVolume, stepSeek, mini mode toggle, and stage toast.
        let beforeVol = volume.integerValue
        stepVolume(5)
        precondition(volume.integerValue == min(100, beforeVol + 5))
        stepVolume(-5)
        precondition(volume.integerValue == beforeVol)
        activeMedia = true
        scale.isEnabled = true
        beginTime = 0
        endTime = 61000
        followingLive = true
        stepSeek(-10_000)
        precondition(!followingLive && currentTime == 51000 && danmaku.isHidden)
        stepSeek(10_000)
        precondition(followingLive && !danmaku.isHidden)
        activeMedia = false
        receive(["kind": "info", "name": "夏天的风", "title": "今晚一起看比赛，决赛直播"])
        precondition(heading.stringValue == "夏天的风  ·  今晚一起看比赛，决赛直播")
        window.contentView?.layoutSubtreeIfNeeded()
        savedMiniFrame = .zero
        setMiniMode(true, announce: false)
        precondition(miniMode && sideHidden && sideButton.isHidden && window.level == .floating)
        precondition(heading.stringValue == "夏天的风" && heading.toolTip == "夏天的风  ·  今晚一起看比赛，决赛直播")
        precondition(abs(window.frame.width - 560) < 1 && abs(window.frame.height - 315) < 1)
        showWindowControls(false)
        precondition(trafficLightButtons().allSatisfy { $0.isHidden } && upperShade.isHidden)
        showWindowControls(true)
        precondition(trafficLightButtons().allSatisfy { !$0.isHidden } && !upperShade.isHidden)
        precondition(lowerDock.isHidden && !miniDock.isHidden && miniDock.frame.height <= 40 && miniDock.frame.width < 260)
        window.contentView?.layoutSubtreeIfNeeded()
        precondition(titlePill.frame.width > 70 && titlePill.frame.maxX <= windowActionsPill.frame.minX - 9)
        showToast("已进入小窗模式（双击或按 Esc 退出）")
        precondition(!stageToast.isHidden && stageToast.frame.width > 120)
        print("mini titlePill", titlePill.frame, "toast", stageToast.frame, "miniDock", miniDock.frame)
        snap(window.contentView!, "miniwindow")
        receive(["kind": "info", "name": "夏天的风超长主播名字测试截断不会溢出胶囊边界测试超长主播名", "title": "忽略"])
        window.contentView?.layoutSubtreeIfNeeded()
        precondition(window.frame.width <= 561 && titlePill.frame.maxX <= windowActionsPill.frame.minX - 9)
        receive(["kind": "info", "name": "粥", "title": "直播标题"])
        window.contentView?.layoutSubtreeIfNeeded()
        precondition(heading.stringValue == "粥" && titlePill.frame.width >= 48 && titlePill.frame.width < 90)
        receive(["kind": "info", "name": "夏天的风", "title": "今晚一起看比赛，决赛直播"])
        hideToast()
        // Verify mini window remembers custom resized frame and position across exit/re-enter.
        let customMini = NSRect(x: 160, y: 180, width: 512, height: 288)
        window.setFrame(customMini, display: true, animate: false)
        saveMiniFramePref(window.frame)
        let savedVol = volume.integerValue
        miniVolume.integerValue = 33
        miniVolumeChanged()
        precondition(volume.integerValue == 33)
        volume.integerValue = savedVol
        volumeChanged()
        let lightsRight = trafficLightButtons().map { $0.convert($0.bounds, to: nil).maxX }.max() ?? 0
        precondition(headerLeading.constant >= lightsRight + 8 && headerTop.constant >= 6)
        print("mini lights", lightsRight, "headerLeading", headerLeading.constant, "headerTop", headerTop.constant)
        // Pressing ⌘L (focusLink) or ⌘B (toggleSidebar) in mini mode must exit mini mode cleanly.
        focusLink()
        precondition(!miniMode && !sideHidden && window.frame.width >= 930 && stage.bounds.width >= 500)
        precondition(heading.stringValue == "夏天的风  ·  今晚一起看比赛，决赛直播")
        setMiniMode(true, announce: false)
        precondition(heading.stringValue == "夏天的风")
        precondition(abs(window.frame.width - customMini.width) < 1 && abs(window.frame.height - customMini.height) < 1)
        precondition(abs(window.frame.origin.x - customMini.origin.x) < 1 && abs(window.frame.origin.y - customMini.origin.y) < 1)
        showWindowControls(false)
        danmakuPopover.animates = false
        showDanmakuSettings()
        precondition(danmakuPopover.isShown && !miniDock.isHidden)
        let fsCheck = NSMenuItem(title: "", action: #selector(NSWindow.toggleFullScreen(_:)), keyEquivalent: "")
        precondition(!window.validateMenuItem(fsCheck))
        toggleSidebar()
        precondition(!danmakuPopover.isShown && window.validateMenuItem(fsCheck))
        danmakuPopover.animates = true
        savedMiniFrame = .zero
        authorName = ""
        roomHeading = AppIdentity.name
        syncHeading()
        precondition(heading.stringValue == "Livenook" && heading.toolTip == nil)
        precondition(!miniMode && !sideHidden && window.frame.width >= 930)
        precondition(!sideButton.isHidden && miniDock.isHidden && headerLeading.constant >= lightsRight + 8 && headerTop.constant >= 6)
        showWindowControls(false)
        precondition(trafficLightButtons().allSatisfy { !$0.isHidden })
        // Verify pin icon toggle and floating top-cluster gap click-through.
        pinWindow()
        precondition(windowPinned && window.level == .floating)
        precondition(pin.contentTintColor == AppPalette.accent)
        pinWindow()
        precondition(!windowPinned && window.level == .normal)
        showWindowControls(true)
        let gapPoint = NSPoint(x: topCluster.frame.midX, y: topCluster.frame.midY)
        precondition(stage.hitTest(gapPoint) !== topCluster && stage.hitTest(gapPoint) !== topCluster.contentView)
        showWindowControls(false)
        showToast("已切换至「原画」")
        let toastGen1 = toastGeneration
        precondition(!stageToast.isHidden && stageToast.frame.width > 100)
        hideToast()
        precondition(stageToast.isHidden && toastGeneration > toastGen1)
        showToast("连续提示验证")
        precondition(!stageToast.isHidden)
        hideToast()
        setPauseEnabled(true)
        precondition(pauseButton.isEnabled && miniPauseButton.isEnabled)
        receive(["kind": "raw"])
        togglePause()
        precondition(paused && position.stringValue == "已暂停")
        miniPauseButton.performClick(nil)
        precondition(!paused && followingLive && position.stringValue == "直播中")
        precondition(!scale.isEnabled && !live.isEnabled)
        timeline(["first": "0", "last": "61000", "current": "59000"])
        togglePause()
        precondition(paused && !followingLive && live.isEnabled)
        togglePause()
        toLive()
        setPauseEnabled(false)
        precondition(!pauseButton.isEnabled && !miniPauseButton.isEnabled)
        setReloadEnabled(true)
        precondition(reloadButton.isEnabled && miniReloadButton.isEnabled)
        print("mute/unmute, slider mute, live edge, scrub, pause and back to live passed")
        fflush(stdout)
        statusTime=0
        timeline(["first":"0","last":"61000","current":"59000"])
        chatNotice("聊天连接已断开，可重连聊天")
        precondition(!chatFooter.isHidden)
        notice("连接已断开",error:true)
        precondition(controls.count==2 && welcome.subtitle=="连接已断开")
        notice("")
        precondition(welcome.subtitle.isEmpty)
        showWindowControls(true)
        quality.selectItem(at:1)
        window.contentView!.layoutSubtreeIfNeeded()
        let short=quality.frame.width
        quality.addItem(withTitle:"蓝光 60 帧")
        quality.selectItem(at:5)
        window.contentView!.layoutSubtreeIfNeeded()
        let long=quality.frame.width
        quality.selectItem(at:1)
        window.contentView!.layoutSubtreeIfNeeded()
        quality.showChoices()
        let anchor=window.convertToScreen(quality.convert(quality.bounds,to:nil))
        precondition(quality.panel!.frame.width >= long && abs(quality.panel!.frame.maxX-anchor.maxX)<0.51)
        quality.dismiss()
        quality.single=true
        quality.isEnabled=false
        window.contentView!.layoutSubtreeIfNeeded()
        let solo=quality.frame.width
        print("widths",short,long,solo)
        precondition(short<70 && long>short && solo<short && solo>=42)
        quality.removeAllItems()
        quality.single=false
        quality.addItems(withTitles:["原画","蓝光","超清","高清","标清"])
        quality.selectItem(at:1)
        quality.isEnabled=true
        showWindowControls(true)
        window.contentView!.layoutSubtreeIfNeeded()
        precondition(reloadButton.title.isEmpty)
        precondition(quality.frame.width<115)
        // Verify locked quality tiers and logged-in logout row in ChoicePicker + AccountStore isolation.
        let prevSite = currentSite
        currentSite = 3
        checkIncrementalQuality()
        updateQuality([
            "selected": "250",
            "options": "[[\"10000\",\"原画\"],[\"400\",\"蓝光\"],[\"250\",\"超清\"]]",
            "locked": "[\"10000\",\"400\"]",
            "loggedIn": "0",
            "busy": "0",
        ])
        precondition(quality.title == "超清" && quality.itemTitles == ["原画（登录后解锁）", "蓝光（登录后解锁）", "超清"])
        precondition(quality.actionIndices == [0, 1] && quality.isEnabled && !quality.single)
        var pickedAction: Int?
        let savedAction = quality.onAction
        quality.onAction = { pickedAction = $0 }
        quality.choose(0)
        precondition(pickedAction == 0 && quality.title == "超清" && quality.indexOfSelectedItem == 2)
        quality.onAction = savedAction
        updateQuality([
            "selected": "10000",
            "options": "[[\"10000\",\"原画\"],[\"400\",\"蓝光\"],[\"250\",\"超清\"]]",
            "locked": "[]",
            "loggedIn": "1",
            "busy": "0",
        ])
        precondition(quality.title == "原画" && quality.itemTitles.last == "退出哔哩哔哩登录")
        precondition(quality.separatorBeforeIndex == 3 && qualityLogoutIndex == 3)
        precondition(accounts.save("bili", payload: "{\"cookie\":\"SESSDATA=demo\",\"name\":\"测试\"}"))
        precondition(accounts.isLoggedIn("bili") && accounts.accountName("bili") == "测试")
        accounts.clear("bili")
        precondition(!accounts.isLoggedIn("bili"))
        currentSite = prevSite
        quality.removeAllItems()
        quality.single=false
        quality.addItems(withTitles:["原画","蓝光","超清","高清","标清"])
        quality.selectItem(at:1)
        quality.isEnabled=true
        window.contentView!.layoutSubtreeIfNeeded()
        let sample=[["晴空","今天这场真精彩！"],["小白","这个配合太默契了"],["西瓜汽水","画面很清楚 🍉"],["远山","刚才那一段太快了，我倒回去看了两遍才发现他是怎么做到的。"],["雨天","期待下一场"],["观众","好耶！"],["月光","慢放看得更清楚"],["日落时分","下次什么时候开始？"],["小林","终于等到啦"],["晨风","好看 [鼓掌]"],["晚霞","很流畅"],["小南","这个回放太有用了"]]
        appendBatch(sample)
        DispatchQueue.main.asyncAfter(deadline:.now()+0.4){
            self.stage.wantsLayer=true
            self.stage.layer?.backgroundColor=self.window.backgroundColor.cgColor
            self.window.contentView?.layoutSubtreeIfNeeded()
            let size=self.window.contentView!.bounds.size
            precondition(self.chatFooter.isHidden && self.chatStatus.stringValue.isEmpty)
            for width:CGFloat in [930,1192,1330] {
                self.window.setContentSize(NSSize(width:width,height:650))
                self.fitPlaybackBar()
                self.window.contentView!.layoutSubtreeIfNeeded()
                for v in [self.danmakuButton,self.danmakuSettingsButton,self.quality,self.reloadButton,self.volume,self.zoomButton,self.history,self.position,self.pauseButton] {
                    let r=v.convert(v.bounds,to:self.buttons)
                    precondition(r.minX >= -6 && r.maxX<=self.buttons.bounds.width+6 && r.width>10)
                }
                for picker in [self.sitePicker,self.quality] {
                    self.showWindowControls(true)
                    let a=self.window.convertToScreen(picker.convert(picker.bounds,to:nil))
                    picker.showChoices()
                    guard let panel=picker.panel else {fatalError("missing picker")}
                    let b=panel.frame
                    print("aligned",width,picker.title,a,b)
                    precondition(abs(a.minX-b.minX)<0.51 && abs(a.maxX-b.maxX)<0.51)
                    precondition(picker===self.quality ? b.minY>=a.maxY : b.maxY<=a.minY)
                    if width==1330 {self.snap(panel.contentView!,picker===self.quality ? "qualities":"sites")}
                    picker.dismiss()
                }
                precondition(self.entry.convert(self.entry.bounds,to:nil).maxX < self.play.convert(self.play.bounds,to:nil).minX)
                precondition(self.entry.bounds.width >= 200)
                precondition(self.folder.convert(self.folder.bounds,to:nil).maxX < self.sitePicker.convert(self.sitePicker.bounds,to:nil).minX)
                precondition(self.sitePicker.convert(self.sitePicker.bounds,to:nil).minY > self.entry.convert(self.entry.bounds,to:nil).maxY)
                self.showWindowControls(true)
                let region=NSRect(x:0,y:0,width:self.stage.bounds.width,height:self.lowerDock.frame.maxY+14)
                if let rep=self.stage.bitmapImageRepForCachingDisplay(in:region) {
                    self.stage.cacheDisplay(in:region,to:rep)
                    try! rep.representation(using:.png,properties:[:])!.write(to:URL(fileURLWithPath:fm.currentDirectoryPath+"/work/build/bar"+String(Int(width))+".png"))
                }
            }
            self.window.setContentSize(size)
            self.fitPlaybackBar()
            self.window.contentView!.layoutSubtreeIfNeeded()
            self.showWindowControls(true)
            self.snap(self.window.contentView!, "fullwindow")
            let root=self.aside
            if let rep=root.bitmapImageRepForCachingDisplay(in:root.bounds){
                root.cacheDisplay(in:root.bounds,to:rep)
                try? rep.representation(using:.png,properties:[:])?.write(to:URL(fileURLWithPath:FileManager.default.currentDirectoryPath+"/work/build/chatdemo.png"))
            }
            for _ in 0..<5 {self.appendBatch(sample)}
            print("pinned",self.pinnedToBottom(),"bounds",self.chat.bounds,self.scroll.contentView.documentVisibleRect)
            self.scroll.contentView.scroll(to:NSPoint(x:0,y:200))
            let beforeY=self.scroll.contentView.documentVisibleRect.minY
            let chatHeightBefore=self.scroll.bounds.height
            self.appendBatch(sample)
            self.snap(self.aside, "chatunread")
            let afterFirstY=self.scroll.contentView.documentVisibleRect.minY
            print("scrolled",self.scroll.contentView.documentVisibleRect,"unread",self.unread)
            precondition(!self.latestPill.isHidden && self.latestVisible && self.chatFooter.isHidden && abs(self.scroll.bounds.height-chatHeightBefore)<0.5 && abs(afterFirstY-beforeY)<0.5)
            for _ in 0..<50 {self.appendBatch(sample)}
            precondition(self.rowLengths.count>500 && abs(self.scroll.contentView.documentVisibleRect.minY-beforeY)<0.5)
            self.showLatest()
            precondition(self.latestPill.isHidden && !self.latestVisible && self.chatFooter.isHidden && self.rowLengths.count==500 && self.pinnedToBottom())
            print("latest",self.pinnedToBottom(),self.unread)
            self.scroll.contentView.scroll(to:NSPoint(x:0,y:600))
            for _ in 0..<95 {self.appendBatch(sample)}
            precondition(self.rowLengths.count==Self.chatReadingBufferLimit && self.rowLengths.reduce(0,+)==self.chat.textStorage?.length)
            self.showLatest()
            precondition(self.rowLengths.count == 500 && self.rowLengths.reduce(0,+) == self.chat.textStorage?.length)
            precondition(!self.chat.string.hasPrefix("\n") && !self.chat.string.hasSuffix("\n"))
            // Oversized single batch exceeding retained cap keeps rowLengths and textStorage consistent.
            let hugeBatch = (0..<520).map { ["观众", "批量消息 \($0)"] }
            self.appendBatch(hugeBatch)
            precondition(
                self.rowLengths.count == Self.chatRetainedLimit
                    && self.rowLengths.reduce(0, +) == self.chat.textStorage?.length
                    && !self.chat.string.hasPrefix("\n") && !self.chat.string.hasSuffix("\n"))
            // Selecting text at bottom + receiving messages + clearing selection must NOT jump to bottom on next message.
            let selStart = max(0, (self.chat.textStorage?.length ?? 20) - 20)
            self.chat.setSelectedRange(NSRange(location: selStart, length: 8))
            let selOriginY = self.scroll.contentView.documentVisibleRect.minY
            self.appendBatch(Array(sample.prefix(10)))
            precondition(!self.chatFollowsBottom && !self.pinnedToBottom() && self.unread == 10 && self.latestVisible)
            self.chat.setSelectedRange(NSRange(location: selStart, length: 0))
            self.appendBatch([["观众", "取消选区后不应突然跳到底部"]])
            precondition(
                !self.chatFollowsBottom && !self.pinnedToBottom() && self.unread == 11 && self.latestVisible
                    && abs(self.scroll.contentView.documentVisibleRect.minY - selOriginY) < 0.5)
            self.showLatest()
            precondition(self.chatFollowsBottom && self.pinnedToBottom() && self.unread == 0 && !self.latestVisible)
            // Exiting fullscreen (height shrink) must keep chat following latest instead of freezing scroll.
            let preFsSize = self.window.contentView!.bounds.size
            self.setImmersive(true)
            self.window.setContentSize(NSSize(width: 1440, height: 900))
            self.window.contentView?.layoutSubtreeIfNeeded()
            self.appendBatch(sample)
            self.setImmersive(false)
            self.window.setContentSize(NSSize(width: preFsSize.width, height: 550))
            self.window.contentView?.layoutSubtreeIfNeeded()
            self.windowDidExitFullScreen(Notification(name: NSWindow.didExitFullScreenNotification))
            self.appendBatch([["观众", "退出全屏后仍应自动滚底"]])
            precondition(self.chatFollowsBottom && self.pinnedToBottom() && !self.latestVisible && self.unread == 0)
            self.window.setContentSize(preFsSize)
            self.checkChatReading()
            precondition(self.source.stringValue=="实时聊天")
            // Verify Danmaku overlay click-through, filter (keywords + 3s dedup), toggle, and store persistence.
            precondition(self.danmaku.hitTest(NSPoint(x: 50, y: 50)) == nil)
            let dmFilter = DanmakuFilter()
            dmFilter.configure(dedup: true, keywords: ["广告", "SPAM"])
            precondition(!dmFilter.accepts("这是广告消息", now: 10.0))
            precondition(!dmFilter.accepts("hello spam!", now: 10.0))
            precondition(dmFilter.accepts("666", now: 10.0))
            precondition(!dmFilter.accepts("666", now: 11.5))
            precondition(dmFilter.accepts("666", now: 13.5))
            var dmCfg = DanmakuConfig.defaults
            dmCfg.opacity = 0.65
            dmCfg.area = .quarter
            dmCfg.blockedKeywords = ["剧透"]
            self.applyDanmakuConfig(dmCfg)
            precondition(DanmakuStore().config == dmCfg)
            self.toggleDanmaku()
            precondition(!self.danmakuStore.config.enabled && self.danmakuMenuItem?.title == "显示弹幕")
            self.applyDanmakuConfig(DanmakuConfig.defaults)
            precondition(self.danmakuStore.config.enabled && self.danmakuMenuItem?.title == "隐藏弹幕")
            let beforeBlockedChat = self.messageCount
            self.danmakuFilter.configure(dedup: false, keywords: ["仅弹幕屏蔽"])
            self.appendBatch([["观众", "仅弹幕屏蔽但聊天保留"]])
            precondition(self.messageCount == beforeBlockedChat + 1)
            // A sparse burst stays ordered across batches, without releasing a whole column at once.
            var queue = DanmakuQueue()
            queue.append(["1", "2", "3", "4", "5"], at: 0)
            precondition(queue.popReady(at: 0) == "1")
            queue.append(["6"], at: 0.1)
            precondition(queue.popReady(at: 0.2) == nil)
            var launched = [String]()
            for frame in 13...90 {
                let now = Double(frame) / 60
                if let text = queue.popReady(at: now) { launched.append(text) }
                precondition(queue.popReady(at: now) == nil)
            }
            precondition(launched == ["2", "3", "4", "5", "6"] && queue.isEmpty)
            queue.append(["7", "8"], at: 3)
            precondition(queue.popReady(at: 3) == "7")
            precondition(queue.popReady(at: 5) == nil && queue.isEmpty)
            // Verify changing speed updates bullets already on screen immediately.
            self.danmaku.clear()
            self.danmaku.enqueue(["实时调速验证"])
            let speedNormal = self.danmaku.activeSpeedsForQA.first ?? 0
            var fastCfg = DanmakuConfig.defaults
            fastCfg.speed = .fast
            self.applyDanmakuConfig(fastCfg)
            let speedFast = self.danmaku.activeSpeedsForQA.first ?? 0
            precondition(speedNormal > 0 && speedFast > speedNormal * 1.3)
            self.applyDanmakuConfig(DanmakuConfig.defaults)
            self.showDanmakuSettings()
            if let dmView = self.danmakuSettingsController?.view {
                self.snap(dmView, "danmaku", backdrop: NSColor(srgbRed: 0.095, green: 0.104, blue: 0.124, alpha: 1))
            }
            self.danmakuPopover.close()
            print("retained",self.rowLengths.count,"received",self.messageCount)
            fflush(stdout);self.stopNow();NSApp.terminate(nil)
        }
    }
}
#endif
