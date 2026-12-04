namespace LynnaLab;

using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;
using Emulation;

/// <summary>
/// The EmulatorManager has ownership of the internal emulator within the context of LynnaLab's GUI.
///
/// Not necessarily associated with a ProjectWorkspace, but having one associated enables more
/// advanced debugging functionality.
/// </summary>
public class EmulatorManager : Frame, IDisposable
{
    // ================================================================================
    // Constructors
    // ================================================================================
    public EmulatorManager(OraclesEmulator emulator, Project? project) : base("Emulator")
    {
        base.DefaultSize = new Vector2(1200.0f, 700.0f);

        this.emulator = emulator;
        this.renderer = new EmulatorRenderer(this);
        tabFrames = [
            new EmulatorTabFrame(this, "General", "Emulator-General.md", RenderGeneralTab),
            new EmulatorTabFrame(this, "Object", "Emulator-Object.md", RenderObjectTab),
            new EmulatorTabFrame(this, "Treasure", "Emulator-Treasure.md", RenderTreasureManagementTab),
            new EmulatorTabFrame(this, "Global Flags", "Emulator-Globalflags.md", RenderGlobalFlagsTab),
            new EmulatorTabFrame(this, "Debugger", "Emulator-Debugger.md", RenderDebuggerTab),
            new EmulatorTabFrame(this, "Memory", "Emulator-Memory.md", RenderMemoryTab),
        ];
        if (project != null)
            this.ProjectInterfacer = new(project);

        this.renderer.Active = true;

        this.ClosedEvent += (_, _) => Top.HaltEmulator();

        emulator.GB.SetLogCallback((s) =>
        {
            if (!Emulator.DoingEvaluate) AppendDebuggerText(s);
        });

        emulator.GB.SetInputCallback(SyncInputCallback);
        emulator.GB.SetAsyncInputCallback(AsyncInputCallback);

        emuThread = new Thread(RunEmuThreadCallback);
        emuThread.Start();
    }

    // ================================================================================
    // Variables
    // ================================================================================
    const string DebuggerHelpText = "This is the SameBoy debugger console. Type commands below.\n";

    readonly List<EmulatorTabFrame> tabFrames;

    OraclesEmulator emulator;
    EmulatorRenderer renderer;
    EmulatorTabFrame? lastFocusedTab = null;

    readonly Thread emuThread;
    readonly Mutex emuMutex = new();
    bool disposed;

    // For sameboy debugger console
    readonly ConcurrentQueue<string> debuggerCommands = new();
    readonly AutoResetEvent debuggerCommandReady = new(false);
    readonly CancellationTokenSource emuCancellation = new();
    readonly object debuggerTextLock = new();
    string debuggerText = DebuggerHelpText;
    string debuggerCurrentLine = "";
    string debuggerLastLine = "";
    int debuggerJumpToBottom;

    // ImGui state
    int hoveringObject;
    int rightClickObjectAddr;
    int selectedMusic = 0;
    int selectedSfx = 0;
    int selectedTreasureID = 0;
    int selectedTreasureParameter = 0;
    int memoryIndex = 0;
    float debuggerInputTextHeight = 0.0f;

    // ================================================================================
    // Properties
    // ================================================================================

    public OraclesEmulator Emulator { get { return emulator; } }
    public bool Paused { get { return Emulator.DebuggerIsStopped; } }

    /// <summary>
    /// SelectedObject points to some area of object memory. Can be a blank slot.
    /// </summary>
    public EmulatorObject? SelectedObject { get; private set; }

    public Project? Project { get { return ProjectInterfacer?.Project; } }
    EmulatorProjectInterfacer? ProjectInterfacer { get; }

    // ================================================================================
    // Public methods
    // ================================================================================

    public override void Render()
    {
        // Reduce surprises by disallowing the emulator from running while we're rendering it and
        // the debug windows. There are no guarantees about where in the execution it may have
        // paused, though.
        emuMutex.WaitOne();
        try
        {
            renderer.Render();
            ImGui.SameLine();

            ImGui.BeginChild("Debugger pane", ImGuiChildFlags.Borders);

            if (ImGui.BeginTabBar("Debugger tabs"))
            {
                foreach (var frame in tabFrames)
                {
                    RenderTabItem(frame);
                }
                ImGui.EndTabBar();
            }

            ImGui.EndChild();

            emulator.Snapshot.FlushWrites();
        }
        finally
        {
            emuMutex.ReleaseMutex();
        }
    }

    /// <summary>
    /// Must call this manually in addition to Render(). Cannot do this within Render(), otherwise
    /// the child windows will disappear when this one is hidden from view (ie. docked).
    /// </summary>
    public void RenderChildWindows()
    {
        emuMutex.WaitOne();
        try
        {
            foreach (Frame tabFrame in tabFrames)
                tabFrame.RenderAsWindow("Emulator");
        }
        finally
        {
            emuMutex.ReleaseMutex();
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        emuCancellation.Cancel();
        debuggerCommandReady.Set();
        emuThread.Join();

        renderer.Dispose();
        emuMutex.Dispose();
        debuggerCommandReady.Dispose();
        emuCancellation.Dispose();
    }

    /// <summary>
    /// Pause emulator execution.
    /// </summary>
    public void Interrupt()
    {
        QueueDebuggerCommand("interrupt");
    }

    /// <summary>
    /// Resume emulator execution. (If a breakpoint is set, this may immediately pause again when it
    /// gets hit.)
    /// </summary>
    public void Continue()
    {
        QueueDebuggerCommand("continue");
    }

    public void SetSelectedObject(ushort? address)
    {
        if (address == null)
        {
            if (SelectedObject == null)
                return;
            SelectedObject = null;
        }
        else
        {
            if (SelectedObject?.Address == address)
                return;
            SelectedObject = new(Emulator.Snapshot, (ushort)address);
        }
    }

    /// <summary>
    /// Capture/restore child window states so that child frames save their state after being popped
    /// out and a new EmulatorManager is created.
    /// </summary>
    public List<bool> CaptureChildWindowStates()
    {
        List<bool> states = new();
        foreach (EmulatorTabFrame tabFrame in tabFrames)
            states.Add(tabFrame.Active);
        return states;
    }

    public void RestoreChildWindowStates(List<bool> states)
    {
        int count = Math.Min(tabFrames.Count, states.Count);
        for (int i = 0; i < count; i++)
            tabFrames[i].Active = states[i];
    }

    // ================================================================================
    // Private methods
    // ================================================================================

    void RunEmuThreadCallback()
    {
        while (!emuCancellation.IsCancellationRequested)
        {
            emuMutex.WaitOne();
            try
            {
                // To improve performance, call Run() many times before relinquishing the mutex.
                // This is important since it only runs about one opcode per invocation.
                for (int i = 0; i < 1000; i++)
                {
                    emulator.Run();
                }
            }
            finally
            {
                emuMutex.ReleaseMutex();
            }
        }
    }

    void QueueDebuggerCommand(string command)
    {
        lock (debuggerTextLock)
        {
            AppendDebuggerText('\n' + ("> " + command) + '\n');
            debuggerJumpToBottom = 5;
        }

        debuggerCommands.Enqueue(command);
        debuggerCommandReady.Set();
    }

    /// <summary>
    /// Input callback while emulator is paused.
    /// </summary>
    string? SyncInputCallback()
    {
        emuMutex.ReleaseMutex();
        try
        {
            string? command;
            while (!emuCancellation.IsCancellationRequested)
            {
                if (debuggerCommands.TryDequeue(out command))
                    return command;

                debuggerCommandReady.WaitOne();
            }

            return "continue";
        }
        finally
        {
            emuMutex.WaitOne();
        }
    }

    /// <summary>
    /// Input callback while emulator is running.
    /// </summary>
    string? AsyncInputCallback()
    {
        if (debuggerCommands.TryDequeue(out string? command))
            return command;

        return null;
    }

    /// <summary>
    /// Can be called from rendering thread or GB execution thread
    /// </summary>
    void AppendDebuggerText(string text)
    {
        lock (debuggerTextLock)
        {
            debuggerText += text;
        }
    }

    void RenderTabItem(EmulatorTabFrame tabFrame)
    {
        if (!tabFrame.Active && ImGui.BeginTabItem(tabFrame.ShortName))
        {
            tabFrame.RenderTab(false, lastFocusedTab != tabFrame);
            ImGui.EndTabItem();

            lastFocusedTab = tabFrame;
        }
    }

    void RenderDebuggerTab(bool justFocused)
    {
        ImGui.PushFont(Top.MonoFont, Top.GlobalConfig.MenuFontSize);

        string text;
        lock (debuggerTextLock)
        {
            text = debuggerText;

            var size = new Vector2(0.0f, ImGui.GetContentRegionAvail().Y - debuggerInputTextHeight);
            ImGui.BeginChild("CHILD", size, 0, ImGuiWindowFlags.AlwaysVerticalScrollbar);
            foreach (string line in text.Split('\n'))
            {
                ImGui.TextWrapped(line);
            }

            if (debuggerJumpToBottom != 0)
            {
                ImGui.SetScrollY(ImGui.GetScrollMaxY());
                debuggerJumpToBottom--;
            }

            ImGui.EndChild();

            if (debuggerJumpToBottom == 1)
            {
                ImGui.SetKeyboardFocusHere();
            }
        }

        Vector2 pos = ImGui.GetCursorScreenPos();

        if (justFocused)
            ImGui.SetKeyboardFocusHere();

        if (ImGui.InputText("##Text input", ref debuggerCurrentLine, Annotation.MAX_TEXT_LENGTH,
            ImGuiInputTextFlags.EnterReturnsTrue))
        {
            if (debuggerCurrentLine.Trim().Length == 0)
                debuggerCurrentLine = debuggerLastLine;

            QueueDebuggerCommand(debuggerCurrentLine);
            debuggerLastLine = debuggerCurrentLine;
            debuggerCurrentLine = "";
        }

        debuggerInputTextHeight = ImGui.GetCursorScreenPos().Y - pos.Y;

        ImGui.PopFont();
    }

    void RenderGeneralTab(bool justFocused)
    {
        ImGui.BeginTable("Variables", 2, ImGuiTableFlags.SizingFixedFit);
        ImGui.TableNextColumn();
        ImGui.PushItemWidth(ImGuiLL.LARGE_ENTRY_ITEM_WIDTH);
        ByteWidget("wLinkHealth");
        WordWidget("wNumRupees", bcd: true);
        if (Emulator.TryEvaluate("wNumOreChunks", out _))
            WordWidget("wNumOreChunks", bcd: true);
        if (Emulator.TryEvaluate("wActiveRing", out GbPointer ptr) && Project != null)
        {
            int val = Emulator.Snapshot.ReadByte(ptr);
            int orig = val;
            ImGuiX.InputHex("wActiveRing", ref val);
            ImGuiLL.ComboBoxFromConstants("Ring", Project.RingMapping, ref val,
                withIntInput: false,
                omitPrefix: false,
                showHelp: false);
            if (val != orig)
                Emulator.Snapshot.WriteByte(ptr, (byte)val);
        }

        ImGui.PopItemWidth();
        ImGui.TableNextColumn();
        ImGui.PushItemWidth(ImGuiLL.LARGE_ENTRY_ITEM_WIDTH);
        ByteWidget("wNumEnemies");
        ByteWidget("wActiveTriggers");
        ByteWidget("wSwitchState");
        ByteWidget("wSpinnerState");

        ImGui.PopItemWidth();
        ImGui.EndTable();

        ImGui.SeparatorText("Audio");
        if (ProjectInterfacer != null)
        {
            if (ImGui.Button("Play Music"))
            {
                Emulator.PlaySound(selectedMusic);
            }
            ImGui.SameLine();
            ImGuiLL.ComboBoxFromConstants("Play music",
                ProjectInterfacer.MusicMapping,
                ref selectedMusic,
                withIntInput: false,
                omitPrefix: false,
                showHelp: false);

            if (ImGui.Button("Play Sound Effect"))
            {
                Emulator.PlaySound(selectedSfx);
            }
            ImGui.SameLine();
            ImGuiLL.ComboBoxFromConstants("Play sound effect",
                ProjectInterfacer.SfxMapping,
                ref selectedSfx,
                withIntInput: false,
                omitPrefix: false,
                showHelp: false);
        }

        int room = Emulator.Snapshot.RoomIndex;
        ImGui.SeparatorText($"Room {room:X3}");

        if (room < 0 || room >= 0x800)
            ImGui.Text($"Invalid room index {room:X3}?.");
        else
        {
            GbPointer flagPtr = Emulator.GetRoomFlagPtr(room);

            Accessor<bool> FlagAccessor(byte bitmask)
            {
                return new(() => (Emulator.Snapshot.ReadByte(flagPtr) & bitmask) != 0,
                    (v) =>
                    {
                        if (v)
                            Emulator.Snapshot.OrByte(flagPtr, bitmask);
                        else
                            Emulator.Snapshot.AndByte(flagPtr, (byte)(0xff ^ bitmask));
                    });
            }

            ImGui.Text($"Flags Address: {flagPtr.Addr:X4}");

            ImGui.BeginTable("Room flags", 2, ImGuiTableFlags.SizingFixedSame);
            ImGui.TableNextColumn();
            ImGuiX.Checkbox("ROOMFLAG_01", FlagAccessor(0x01));
            ImGuiX.Checkbox("ROOMFLAG_02", FlagAccessor(0x02));
            ImGuiX.Checkbox("ROOMFLAG_04", FlagAccessor(0x04));
            ImGuiX.Checkbox("ROOMFLAG_08", FlagAccessor(0x08));
            ImGui.TableNextColumn();
            ImGuiX.Checkbox("ROOMFLAG_VISITED", FlagAccessor(0x10));
            ImGuiX.Checkbox("ROOMFLAG_ITEM", FlagAccessor(0x20));
            ImGuiX.Checkbox("ROOMFLAG_40", FlagAccessor(0x40));
            ImGuiX.Checkbox("ROOMFLAG_80", FlagAccessor(0x80));
            ImGui.EndTable();
        }

        int dungeon = Emulator.Snapshot.ReadSymbolByte("wDungeonIndex");
        int floor = Emulator.Snapshot.ReadSymbolByte("wDungeonFloor");
        ImGui.SeparatorText(dungeon == 0xff ? "Dungeon: None"
            : $"Dungeon {dungeon:X}, floor {floor:X}");

        if (Project == null)
            ImGui.Text("Must have a project loaded.");
        else
        {
            if (dungeon < Project.NumDungeons)
            {
                ImGui.BeginTable("Dungeon Table", 2, ImGuiTableFlags.SizingFixedFit);
                ImGui.TableNextColumn();

                ImGui.PushItemWidth(ImGuiLL.LARGE_ENTRY_ITEM_WIDTH);
                FlagWidget("Boss Key",   "wDungeonBossKeys", dungeon);
                ImGui.SameLine();
                FlagWidget("Compass",    "wDungeonCompasses", dungeon);
                ImGui.SameLine();
                FlagWidget("Map",        "wDungeonMaps", dungeon);
                ByteWidget("Small Keys", Emulator.Evaluate("wDungeonSmallKeys") + dungeon);
                ImGui.PopItemWidth();

                ImGui.TableNextColumn();

                // Roughly center the reset dungeon button vertically in the table
                ImGui.SetCursorScreenPos(ImGui.GetCursorScreenPos() +
                                         new Vector2(ImGuiX.Unit(10.0f), ImGui.GetItemRectSize().Y / 2));
                if (ImGui.Button("Reset Dungeon"))
                {
                    Modal.YesNoModal("Reset Dungeon",
                        "Reset the dungeon? All room flags + obtained keys, etc will be reset.",
                        (yes) =>
                        {
                            if (!yes)
                                return;

                            ResetDungeon(Project.GetDungeon(dungeon));
                        });
                }

                ImGui.EndTable();

                ImGui.Separator();
            }
            else if (dungeon != 0xff)
                ImGui.Text($"Dungeon index {dungeon:X} is invalid?");
        }
    }

    void ResetDungeon(Dungeon d)
    {
        // Reset all room flags
        foreach (Room room in d.GetAllRooms())
        {
            GbPointer flagAddr = Emulator.GetRoomFlagPtr(room.Index);
            Emulator.Snapshot.WriteByte(flagAddr, 0);
        }

        try
        {
            Emulator.Snapshot.SetFlag("wDungeonBossKeys", d.Index, false);
            Emulator.Snapshot.SetFlag("wDungeonCompasses", d.Index, false);
            Emulator.Snapshot.SetFlag("wDungeonMaps", d.Index, false);
            Emulator.Snapshot.WriteByte(Emulator.Evaluate("wDungeonSmallKeys") + d.Index, 0);
        }
        catch (EmulatorException e)
        {
            Modal.DisplayErrorMessage("Error in dungeon reset (partially completed?)", e);
        }
    }

    void RenderTreasureManagementTab(bool justFocused)
    {
        if (Project == null)
        {
            ImGui.Text("Need an active project.");
            return;
        }

        ImGui.PushItemWidth(ImGuiLL.ENTRY_ITEM_WIDTH);

        if (ImGui.BeginTabBar("Treasure Tabs"))
        {
            if (ImGui.BeginTabItem("Give/Lose"))
            {
                ImGuiLL.ComboBoxFromConstants("Treasure",
                    Project.TreasureMapping,
                    ref selectedTreasureID,
                    withIntInput: true,
                    omitPrefix: false,
                    showHelp: false);
                ImGuiX.InputHex("Parameter (level/quantity/etc)", ref selectedTreasureParameter,
                    min: 0, max: 255);

                if (ImGui.Button("Give treasure"))
                {
                    Emulator.GiveTreasure(
                        (byte)selectedTreasureID,
                        (byte)selectedTreasureParameter);
                }
                ImGui.SameLine();
                if (ImGui.Button("Lose treasure"))
                {
                    Emulator.LoseTreasure((byte)selectedTreasureID);
                }

                ImGui.Separator();

                if (Emulator.GetTreasureParameterPtr(selectedTreasureID, out GbPointer ptr))
                {
                    ByteWidget($"{Emulator.DescribeAddress(ptr)} (current parameter)", ptr);
                }

                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("Obtained Treasure Flags"))
            {
                if (ImGui.BeginChild("Treasure flags"))
                {
                    ConstantsMapping mapping = Project.TreasureMapping;

                    for (int t = 0; t < Project.NumTreasures; t++)
                    {
                        FlagWidget(mapping.ByteToString((byte)t),
                            "wObtainedTreasureFlags",
                            t);
                    }
                }
                ImGui.EndChild();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("Rings"))
            {
                if (ImGui.BeginChild("Rings"))
                {
                    for (int i = 0; i < Project.Eval("NUM_RINGS"); i++)
                    {
                        FlagWidget(Project.RingMapping.ByteToString((byte)i),
                            "wRingsObtained",
                            i);
                    }
                }
                ImGui.EndChild();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        ImGui.PopItemWidth();
    }

    void RenderGlobalFlagsTab(bool justFocused)
    {
        if (Project == null)
        {
            ImGui.Text("Need a project loaded.");
            return;
        }

        if (ImGui.BeginChild("Global flags"))
        {
            for (int i = 0; i < Project.Eval("NUM_GLOBALFLAGS"); i++)
            {
                FlagWidget(Project.GlobalFlagMapping.ByteToString((byte)i),
                    "wGlobalFlags",
                    i);
            }
        }
        ImGui.EndChild();
    }

    void RenderObjectTab(bool justFocused)
    {
        int nextHoveringObject = 0;

        if (Project == null || ProjectInterfacer == null)
        {
            ImGui.Text("Must have a project loaded.");
            goto end;
        }

        float childSize = ImGui.GetContentRegionAvail().X / 4.0f;

        // Prompt to spawn an object
        void SpawnModalCommon(GbPointer ptr, EmulatorObjectClass cls, bool treasureObject)
        {
            int chosenID = 0;
            int chosenSubID = 0;
            int chosenVar03 = 0;
            int chosenX = 0x38, chosenY = 0x38;
            string name = treasureObject ? "Treasure Object" : cls.Name;

            Modal.OpenModal($"Spawn {name}", () =>
            {
                // Need a minimum width so that size doesn't fluctuate
                ImGui.BeginChild("Child", ImGuiX.Unit(550.0f, 0.0f), ImGuiChildFlags.AutoResizeY);

                ImGui.PushItemWidth(ImGuiLL.ENTRY_ITEM_WIDTH);

                if (treasureObject)
                {
                    chosenID = 0x60;

                    // Treasure ID is actually SubID, SubID is actually var03. I guess.

                    ImGuiLL.ComboBoxFromConstants("Treasure", Project.TreasureMapping, ref chosenSubID,
                        withIntInput: true,
                        omitPrefix: false,
                        showHelp: false);

                    ImGuiX.InputHex("SubID", ref chosenVar03);

                    if (chosenSubID < Project.NumTreasures)
                    {
                        var group = Project.GetIndexedDataType<TreasureGroup>(chosenSubID);
                        ImGui.SameLine();
                        string name = group.GetTreasureObject(chosenVar03)?.Name ?? "Non-existent";
                        ImGui.Text($"({name})");
                    }
                }
                else
                {
                    ImGuiLL.ComboBoxFromConstants("ID", cls.ConstantsMapping, ref chosenID,
                        withIntInput: true,
                        omitPrefix: false,
                        showHelp: false);
                    ImGuiX.InputHex("SubID", ref chosenSubID);
                    ImGuiX.InputHex("Var03", ref chosenVar03);
                }

                ImGuiX.InputHex("X", ref chosenX);
                ImGuiX.InputHex("Y", ref chosenY);
                ImGui.PopItemWidth();

                bool retval = false;
                if (ImGui.Button("OK"))
                {
                    // Best-effort check for whether the slot is in use already. But race conditions
                    // are possible.
                    if (Emulator.Snapshot.ReadByte(ptr) != 0)
                    {
                        Modal.DisplayErrorMessage($"Couldn't spawn object (slot {ptr.Addr:X4} already in use?)");
                    }
                    else
                    {
                        Emulator.Snapshot.WriteByte(ptr, 1);
                        Emulator.Snapshot.WriteByte(ptr + 1, (byte)chosenID);
                        Emulator.Snapshot.WriteByte(ptr + 2, (byte)chosenSubID);
                        Emulator.Snapshot.WriteByte(ptr + 3, (byte)chosenVar03);
                        Emulator.Snapshot.WriteByte(ptr + 0xb, (byte)chosenY);
                        Emulator.Snapshot.WriteByte(ptr + 0xd, (byte)chosenX);
                    }
                    retval = true;
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel"))
                {
                    retval = true;
                }

                ImGui.EndChild();
                return retval;
            });
        }
        void SpawnModal(GbPointer ptr, EmulatorObjectClass cls)
        {
            SpawnModalCommon(ptr, cls, false);
        }

        // Like above, but for treasure objects specifically
        void SpawnTreasureObjectModal(GbPointer ptr)
        {
            SpawnModalCommon(ptr, ProjectInterfacer.InteractionObjectClass, true);
        }

        void RenderSection(EmulatorObjectClass cls)
        {
            string name = cls.Plural;
            if (cls.Offset == 0)
                name = "Special/Items";
            ImGui.BeginChild(name, new(childSize, 0.0f), ImGuiChildFlags.AutoResizeY);
            ImGui.SeparatorText(name);
            for (int addr = 0xd000 + cls.Offset; addr < 0xe000; addr += 0x100)
            {
                EmulatorObjectClass clsOverride = ProjectInterfacer.GetObjectClass(addr);
                EmulatorObject obj = new(Emulator.Snapshot, (ushort)addr);
                string text;
                if (obj.Enabled == 0)
                {
                    text = "----";
                }
                else
                {
                    text = clsOverride.GetName(obj.Memory[1], withPrefix: false);
                }

                if (hoveringObject == addr)
                    ImGui.TextColored(Color.LightBlue, text);
                else
                    ImGui.Text(text);

                if (ImGui.IsItemHovered())
                {
                    nextHoveringObject = addr;
                    if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                    {
                        SetSelectedObject(obj.Address);
                    }
                    else if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                    {
                        ImGui.OpenPopup("EmptyRightClickMenu");
                        rightClickObjectAddr = addr;
                    }
                }
            }

            if (ImGui.BeginPopup("EmptyRightClickMenu"))
            {
                EmulatorObjectClass clsOverride = ProjectInterfacer.GetObjectClass(rightClickObjectAddr);
                GbPointer ptr = new((ushort)rightClickObjectAddr, 1);
                if (ImGui.Selectable($"Spawn {clsOverride.Name}"))
                {
                    SpawnModal(ptr, clsOverride);
                }
                if (cls.Offset == 0x40 && ImGui.Selectable("Spawn Treasure Object"))
                {
                    SpawnTreasureObjectModal(ptr);
                }
                if (Emulator.Snapshot.ReadByte(ptr) != 0 && ImGui.Selectable("Delete"))
                {
                    EmulatorObject obj = new(Emulator.Snapshot, ptr.Addr);
                    obj.Delete();
                }
                ImGui.EndPopup();
            }
            ImGui.EndChild();
        }

        ImGui.PushFont(Top.MonoFont, 0.0f);

        if (SelectedObject == null)
        {
            RenderSection(ProjectInterfacer.SpecialObjectClass); // Also does items
            ImGui.SameLine();
            RenderSection(ProjectInterfacer.InteractionObjectClass);
            ImGui.SameLine();
            RenderSection(ProjectInterfacer.EnemyObjectClass);
            ImGui.SameLine();
            RenderSection(ProjectInterfacer.PartObjectClass);
        }
        else if (ImGui.Button("Back"))
        {
            SetSelectedObject(null);
        }
        else
        {
            string name = ProjectInterfacer.GetObjectClass(SelectedObject.Address).GetName(SelectedObject.ID);
            ImGui.SeparatorText("Object Info");
            ImGui.Text($"Addr:  {SelectedObject.Address:X4}");

            if (SelectedObject.Enabled == 0)
                ImGui.Text("Object is disabled.");
            else
            {
                ImGui.Text($"ID:    {SelectedObject.Memory[1]:X2} ({name})");
                ImGui.Text($"SubID: {SelectedObject.Memory[2]:X2}");

                if (ImGui.Button("Delete"))
                {
                    SelectedObject.Delete();
                }
            }

            ImGui.SeparatorText("Object Memory");
            ImGuiX.HexEditor($"Hex {SelectedObject.Address:X4}",
                SelectedObject.ReadByte, SelectedObject.WriteByte,
                0x40, SelectedObject.Address);
        }

        ImGui.PopFont();

        end:
        hoveringObject = nextHoveringObject;
    }

    void RenderMemoryTab(bool justFocused)
    {
        string[] options = [
            "System Bus",
            "Wram",
        ];

        ImGui.Combo("Memory Type", ref memoryIndex, options, options.Length);

        Func<int, byte> readByte;
        Action<int, byte> writeByte;
        int length;

        Func<int, GbPointer> getPtr;

        if (memoryIndex == 0) // System bus
        {
            getPtr = (int i) => new GbPointer(i, OraclesEmulator.DefaultBank(i));
            length = 0x10000;
        }
        else if (memoryIndex == 1) // WRAM
        {
            getPtr = (int i) => i < 0x1000
                ? new GbPointer(0xc000 + (i & 0xfff), 0)
                : new GbPointer(0xd000 + (i & 0xfff), (short)(i >> 12));
            length = 0x8000;
        }
        else
        {
            throw new Exception();
        }

        readByte = (i) => Emulator.Snapshot.ReadByte(getPtr(i));
        writeByte = (i, b) => Emulator.Snapshot.WriteByte(getPtr(i), b);

        var style = ImGui.GetStyle();
        float barHeight = ImGui.GetTextLineHeight()
                          + style.SeparatorSize
                          + style.ItemSpacing.Y * 2;

        ImGui.BeginChild($"Hex {options[memoryIndex]}", ImGui.GetContentRegionAvail() - new Vector2(0.0f, barHeight));

        int addr = ImGuiX.HexEditor("Memory", readByte, writeByte, length,
            addressEvaluator: (s) =>
            {
                // If it's a hex number, try to parse it directly. Must do this because while
                // TryEvaluate() does return a result, it doesn't automatically assume hexadecimal input.
                // This is a bit inconsistent, since on the Evaluate() path hex numbers will need to
                // be prefixed with "$"...
                if (int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int val))
                {
                    return val;
                }
                else if (Emulator.TryEvaluate(s, out GbPointer ptr))
                {
                    if (memoryIndex == 0) // System bus
                        return ptr.Addr;

                    // WRAM
                    var memoryArea = ptr.GetMemoryArea();
                    if (memoryArea == EmulatorMemoryArea.WRAM0)
                        return ptr.Addr & 0xfff;
                    else if (memoryArea == EmulatorMemoryArea.WRAMX && ptr.IsBanked)
                        return ptr.Bank * 0x1000 + (ptr.Addr & 0xfff);
                    else
                        return null;
                }
                else
                    return null;
            });

        ImGui.EndChild();

        ImGui.Separator();

        if (addr != -1)
        {
            string desc = Emulator.DescribeAddress(getPtr(addr));
            ImGui.Text($"{addr:X4}: {desc}");
        }
    }

    // TODO: Write at vblank only

    void ByteWidget(string label)
    {
        TryWidget(() =>
        {
            GbPointer pointer = emulator.Evaluate(label);
            ByteWidget(label, pointer);
        });
    }

    void ByteWidget(string label, GbPointer pointer)
    {
        ImGuiX.InputHex(label, ref emulator.Wram[pointer.Addr & 0x1fff]);
    }

    void WordWidget(string label, bool bcd = false)
    {
        TryWidget(() =>
        {
            GbPointer ptr = emulator.Evaluate(label);
            int val = emulator.Snapshot.ReadWord(ptr);
            if (ImGuiX.InputHex(label, ref val, digits:4))
            {
                if (bcd)
                    val = BcdRound(val);
                emulator.WriteWordSync(ptr, (ushort)val);
            }
        });
    }

    void FlagWidget(string label, string baseAddr, int index)
    {
        TryWidget(() =>
        {
            GbPointer ptr = Emulator.Evaluate(baseAddr);
            bool val = Emulator.Snapshot.GetFlag(ptr, index);
            if (ImGui.Checkbox($"{label}##{index}", ref val))
            {
                Emulator.Snapshot.SetFlag(ptr, index, val);
            }
        });
    }

    void TryWidget(Action action)
    {
        try
        {
            action();
        }
        catch (EmulatorException e)
        {
            ImGui.Text("ERROR: " + e.Message);
        }
    }

    /// <summary>
    /// Hacky function which converts a hexadecimal number to the "nearest" BCD-encoded number. IE.
    /// 3A rounds up to 40 (because 39+1 should be 40), and 3F rounds down to 39.
    /// </summary>
    int BcdRound(int value)
    {
        int result = 0;
        int inc = 0;
        for (int i = 0; i < 4; i++)
        {
            int d = ((value >> (i * 4)) + inc) & 0xf;
            inc = 0;
            if (d >= 0xa)
            {
                if (d < 0xd)
                {
                    inc = 1;
                    d = 0;
                }
                else
                {
                    d = 9;
                    inc = 0;
                }
            }
            result |= d << (i * 4);
        }
        return result;
    }

    sealed class EmulatorTabFrame : Frame
    {
        public EmulatorTabFrame(EmulatorManager manager, string tabName, string markdownFile,
                                Action<bool> renderTab)
            : base("Emulator " + tabName)
        {
            this.manager = manager;
            this.tabName = tabName;
            this.markdownFile = markdownFile;
            this.renderTab = renderTab;
            this.ShortName = tabName;

            DefaultSize = new(800.0f, 600.0f);
        }

        readonly EmulatorManager manager;
        readonly string tabName;
        readonly string markdownFile;
        readonly Action<bool> renderTab;

        public string ShortName { get; }

        public override void Render()
        {
            RenderTab(true, false);
        }

        public void RenderTab(bool poppedOut, bool justFocused)
        {
            if (poppedOut)
            {
                ImGuiLL.SeparatorWithHelpButton(tabName, markdownFile, manager.Project);
            }
            else if (ImGuiLL.SeparatorWithHelpAndButton(tabName, markdownFile, "Pop out",
                                                        manager.Project))
            {
                Active = true;
                return;
            }

            renderTab(justFocused);
        }
    }
}
