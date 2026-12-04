#nullable disable
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using VeldridBackend;

namespace LynnaLab;

/// <summary>
/// Helper functions for ImGui usage
/// </summary>
public static class ImGuiX
{
    // ================================================================================
    // Variables
    // ================================================================================

    static ImGuiStyle backupStyle;

    static Stack<float> alphaStack = new Stack<float>();
    static Stack<Interpolation> interpolationStack = new Stack<Interpolation>();

    // Target object to use in ImDraw callbacks
    static IntPtr renderCallbackTarget;

    // ================================================================================
    // Properties
    // ================================================================================

    /// <summary>
    /// Use this for sizing windows such that they can be scaled by changing this value.
    /// </summary>
    public static float ScaleUnit
    {
        get
        {
            if (Top.GlobalConfig.OverrideSystemScaling)
                return Math.Max(Top.GlobalConfig.DisplayScaleFactor, 1.0f);
            else
                return Top.Backend.WindowDisplayScale;
        }
    }


    public static float TOOLTIP_WINDOW_WIDTH { get { return Unit(500.0f); } }


    // ================================================================================
    // Public methods
    // ================================================================================

    /// <summary>
    /// Multiply input value by the ScaleUnit, for DPI-independent positioning.
    /// </summary>
    public static float Unit(float value)
    {
        return value * ScaleUnit;
    }

    /// <summary>
    /// Multiply input vector by the ScaleUnit, for DPI-independent positioning.
    /// </summary>
    public static Vector2 Unit(Vector2 value)
    {
        return value * ScaleUnit;
    }

    /// <summary>
    /// Multiply input vector by the ScaleUnit, for DPI-independent positioning.
    /// </summary>
    public static Vector2 Unit(float x, float y)
    {
        return new Vector2(x, y) * ScaleUnit;
    }

    /// <summary>
    /// Save initial style information so that it can be reset and rescaled later.
    /// </summary>
    public unsafe static void BackupStyle()
    {
        ImGuiStyle* stylePtr = ImGui.GetStyle();
        backupStyle = *stylePtr;
    }

    /// <summary>
    /// Call this after updating scale ratio or style.
    /// </summary>
    public unsafe static void UpdateStyle()
    {
        ImGuiStylePtr stylePtr = ImGui.GetStyle();
        *(ImGuiStyle*)stylePtr = backupStyle;

        stylePtr.ScaleAllSizes(ScaleUnit);
        stylePtr.FontSizeBase = 20.0f;
        stylePtr.FontScaleDpi = ScaleUnit;

        if (Top.GlobalConfig.LightMode)
            ImGui.StyleColorsLight();
        else
            ImGui.StyleColorsDark();
    }

    public static unsafe ImFontPtr LoadFont(string filename, ImFontConfig? config = null)
    {
        string path = Top.FontDir + filename;
        if (config != null)
            return ImGui.GetIO().Fonts.AddFontFromFileTTF(path, 0.0f, (ImFontConfig)config);
        else
            return ImGui.GetIO().Fonts.AddFontFromFileTTF(path, 0.0f);
    }

    public static Vector2 GetScroll()
    {
        return new Vector2(ImGui.GetScrollX(), ImGui.GetScrollY());
    }

    public static void SetScroll(Vector2 scroll)
    {
        ImGui.SetScrollX(scroll.X);
        ImGui.SetScrollY(scroll.Y);
    }

    /// <summary>
    /// Shift cursor position by the specified amount. Should remain within the current window
    /// boundaries (if not, you must draw something there like "ImGui.Dummy()" to force the window
    /// to extend in size or ImGui will error out)
    /// </summary>
    public static void ShiftCursorScreenPos(Vector2 delta)
    {
        var pos = ImGui.GetCursorScreenPos() + delta;
        ImGui.SetCursorScreenPos(pos);
    }

    public static void ShiftCursorScreenPos(float x, float y)
    {
        ShiftCursorScreenPos(new Vector2(x, y));
    }

    /// <summary>
    /// All subsequent images will have this alpha (transparency) applied to them when drawn
    /// </summary>
    public static void PushAlpha(float alpha)
    {
        alphaStack.Push(alpha);
        AddCallback(new RenderCallbackData
        {
            Target = renderCallbackTarget,
            Type = ImGuiXCallback.SetAlpha,
            Alpha = alpha,
        });
    }

    public static void PopAlpha()
    {
        alphaStack.Pop();
        float alpha = 1.0f;
        if (alphaStack.Count != 0)
            alpha = alphaStack.Peek();
        AddCallback(new RenderCallbackData
        {
            Target = renderCallbackTarget,
            Type = ImGuiXCallback.SetAlpha,
            Alpha = alpha,
        });
    }

    /// <summary>
    /// All subsequent images will be rendered with this interpolation mode
    /// </summary>
    public static void PushInterpolation(Interpolation mode)
    {
        interpolationStack.Push(mode);
        AddCallback(new RenderCallbackData
        {
            Target = renderCallbackTarget,
            Type = ImGuiXCallback.SetInterpolation,
            Interpolation = (int)mode,
        });
    }

    public static void PopInterpolation()
    {
        interpolationStack.Pop();
        Interpolation mode = Interpolation.Nearest; // Default interpolation mode
        if (interpolationStack.Count != 0)
            mode = interpolationStack.Peek();
        AddCallback(new RenderCallbackData
        {
            Target = renderCallbackTarget,
            Type = ImGuiXCallback.SetInterpolation,
            Interpolation = (int)mode,
        });
    }

    // ================================================================================
    // Function wrappers and widgets
    // ================================================================================

    /// <summary>
    /// Like ImGui.Begin but takes a callback for something to do when window is closed
    /// </summary>
    public static bool Begin(string name, Action onClose)
    {
        bool value = true;
        bool retval = ImGui.Begin(name, ref value);
        if (!value)
            onClose();
        return retval;
    }

    /// <summary>
    /// ImGui.NET's wrapper for BeginTabItem doesn't support passing "null" in the p_open parameter,
    /// so we must have a custom implementation to support that.
    /// See: https://github.com/ImGuiNET/ImGui.NET/issues/495
    /// </summary>
    public static unsafe bool BeginTabItem(string label, ImGuiTabItemFlags flags)
    {
        byte* native_label = (byte*)Marshal.StringToCoTaskMemUTF8(label);
        bool ret;
        ret = ImGui.BeginTabItem(native_label, (bool*)0, flags);
        Marshal.FreeCoTaskMem((nint)native_label);
        return ret;
    }

    /// <summary>
    /// Alternate version of ImGui.Combo() which takes an Accessor<int>.
    /// </summary>
    public static bool Combo(string name, Accessor<int> selection, IList<string> options)
    {
        bool retval = false;
        int oldSelection = selection.Get();
        if (ImGui.BeginCombo(name, options[oldSelection]))
        {
            for (int i = 0; i < options.Count; i++)
            {
                bool selected = oldSelection == i;
                string v = options[i];
                if (ImGui.Selectable(v, selected))
                {
                    selection.Set(i);
                    retval = true;
                }
                if (selected)
                    ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
        return retval;
    }

    /// <summary>
    /// Alternate version of ImGui.Combo() which takes the name of the selected value, rather than
    /// just an index.
    /// </summary>
    public static bool Combo(string name, Accessor<string> selection, IEnumerable<string> options)
    {
        bool retval = false;
        string oldSelection = selection.Get();
        if (ImGui.BeginCombo(name, oldSelection))
        {
            foreach (string v in options)
            {
                bool selected = v == oldSelection;
                if (ImGui.Selectable(v, selected))
                {
                    selection.Set(v);
                    retval = true;
                }
                if (selected)
                    ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
        return retval;
    }

    public static bool SliderInt(string name, Accessor<int> accessor, int min, int max)
    {
        int value = accessor.Get();
        bool retval = ImGui.SliderInt(name, ref value, min, max);
        if (retval)
            accessor.Set(value);
        return retval;
    }

    /// <summary>
    /// Set the Drag/Drop payload with an unmanaged type (ie. an int, or a struct which does not
    /// point to any managed types)
    /// </summary>
    public static unsafe void SetDragDropPayload<T>(string type, T payload) where T : unmanaged
    {
        IntPtr ptr = (IntPtr)(&payload);
        ImGui.SetDragDropPayload(type, ptr, (uint)sizeof(T));
    }

    public static unsafe T? AcceptDragDropPayload<T>(string type) where T : unmanaged
    {
        ImGuiPayloadPtr payload = ImGui.AcceptDragDropPayload(type);
        if (payload.IsNull)
            return null;
        Debug.Assert(payload.DataSize == sizeof(T));

        IntPtr ptr = (IntPtr)payload.Data;
        return Marshal.PtrToStructure<T>(ptr);
    }

    /// <summary>
    /// Register GCHandle for main ImGuiController instance
    /// </summary>
    public static void SetRenderCallbackTarget(IntPtr target)
    {
        renderCallbackTarget = target;
    }

    /// <summary>
    /// Data passed to the render callback.
    /// </summary>
    public struct RenderCallbackData
    {
        public IntPtr Target;
        public ImGuiXCallback Type;
        public float Alpha;
        public int Interpolation;
    }

    /// <summary>
    /// Queues a render callback on the current window's draw list.
    /// </summary>
    static unsafe void AddCallback(RenderCallbackData data)
    {
        IntPtr ptr = Marshal.AllocHGlobal(sizeof(RenderCallbackData));
        *(RenderCallbackData*)ptr = data;
        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        drawList.AddCallback(&ImGuiController.RenderCallback, (void*)ptr);
    }

    /// <summary>
    /// Convenience method for rendering images
    /// </summary>
    public static void DrawImage(TextureBase texture, float scale = 1.0f, Vector2? topLeft = null, Vector2? bottomRight = null)
    {
        if (bottomRight == null)
        {
            topLeft = new Vector2(0, 0);
            bottomRight = new Vector2(texture.Width, texture.Height);
        }
        Vector2 drawSize = (Vector2)(bottomRight - topLeft);
        Vector2 totalSize = new Vector2(texture.Width, texture.Height);
        ImGui.Image(texture.GetBinding(), drawSize * scale,
                    (Vector2)topLeft / totalSize, (Vector2)bottomRight / totalSize);
    }

    /// <summary>
    /// A checkbox which takes a boolean property as a parameter, wrapped through the Accessor
    /// class
    /// </summary>
    public static bool Checkbox(string name, Accessor<bool> accessor)
    {
        bool value = accessor.Get();
        bool changed = ImGui.Checkbox(name, ref value);
        if (changed)
            accessor.Set(value);
        return changed;
    }

    /// <summary>
    /// A checkbox with a callback
    /// </summary>
    public static void Checkbox(string name, bool initial, Action<bool> onChanged)
    {
        bool value = initial;
        bool changed = ImGui.Checkbox(name, ref value);
        if (changed)
            onChanged(value);
    }

    /// <summary>
    /// Color picker with a callback
    /// </summary>
    public static void ColorEdit(string name, Vector4 initial, Action<Vector4> onChanged)
    {
        if (ImGui.ColorEdit4(
            name,
            ref initial,
            ImGuiColorEditFlags.NoInputs
            | ImGuiColorEditFlags.NoLabel
            | ImGuiColorEditFlags.NoAlpha
        ))
        {
            onChanged(initial);
        }
    }

    /// <summary>
    /// Hex input field, takes a ref int. Returns true if value was changed.
    /// </summary>
    public static unsafe bool InputHex(string name, ref int value,
                                       int digits = 2, int min = 0, int max = int.MaxValue)
    {
        int v = value;
        int step = 1;
        int stepFast = 16;
        ImGui.InputScalar(name, ImGuiDataType.S32, (IntPtr)(&v),
                          (IntPtr)(&step), (IntPtr)(&stepFast), $"%0{digits}X",
                          ImGuiInputTextFlags.CharsHexadecimal);

        if (value == v || v < min || v > max)
            return false;
        value = v;
        return true;
    }

    /// <summary>
    /// Hex input field, takes an initial value + callback function.
    /// </summary>
    public static void InputHex(string name, int initial, Action<int> changed,
                                int digits = 2, int min = 0, int max = int.MaxValue)
    {
        int value = initial;
        if (InputHex(name, ref value, digits, min, max))
            changed(value);
    }

    /// <summary>
    /// Hex input field, takes a property accessor.
    /// </summary>
    public static void InputHex(string name, Accessor<int> accessor,
                                int digits = 2, int min = 0, int max = int.MaxValue)
    {
        int value = accessor.Get();
        bool changed = InputHex(name, ref value, digits, min, max);
        if (changed)
            accessor.Set(value);
    }

    /// <summary>
    /// Hex input field, takes a ref byte. Returns true if value was changed.
    /// </summary>
    public static unsafe bool InputHex(string name, ref byte value,
                                       int digits = 2, int min = 0, int max = int.MaxValue)
    {
        int v = value;
        bool retval = InputHex(name, ref v, digits, min, max);
        value = (byte)v;
        return retval;
    }

    /// <summary>
    /// Menu item that behaves as a checkbox
    /// </summary>
    public static bool MenuItemCheckbox(string name, ref bool value)
    {
        return ImGui.MenuItem(name, (string)null, ref value);
    }

    /// <summary>
    /// Menu item that behaves as a checkbox, with an accessor for the value
    /// </summary>
    public static void MenuItemCheckbox(string name, Accessor<bool> accessor, Action<bool> onChanged = null)
    {
        bool value = accessor.Get();
        bool changed = ImGui.MenuItem(name, (string)null, ref value);
        if (changed)
        {
            accessor.Set(value);
            onChanged?.Invoke(value);
        }
    }

    /// <summary>
    /// Menu item that behaves as a checkbox, with a callback
    /// </summary>
    public static void MenuItemCheckbox(string name, bool initial, Action<bool> onChanged)
    {
        bool value = initial;
        bool changed = ImGui.MenuItem(name, (string)null, ref value);
        if (changed)
            onChanged(value);
    }

    /// <summary>
    /// Same as Text() but centers the text in the available region horizontally. Not for multiline
    /// text.
    /// </summary>
    public static void TextCentered(string text)
    {
        var avail = ImGui.GetContentRegionAvail();
        var size = ImGui.CalcTextSize(text);

        if (size.X < avail.X)
        {
            var shiftVector = new Vector2(((avail - size) / 2).X, 0.0f);
            ShiftCursorScreenPos(shiftVector);
        }

        ImGui.Text(text);
    }

    /// <summary>
    /// Draws a line of text centered at the given position.
    /// As this is meant to be used for rendering stuff, it always renders text in white, rather
    /// than respecting the current style.
    /// </summary>
    public static void DrawTextAt(string text, Vector2 pos)
    {
        Vector2 textSize = ImGui.CalcTextSize(text);
        ImGui.SetCursorScreenPos(pos - textSize / 2 + new Vector2(1, 0));
        ImGui.TextColored(new Vector4(1.0f, 1.0f, 1.0f, 1.0f), text);
    }

    /// <summary>
    /// A tooltip with a standardized window size
    /// </summary>
    public static void Tooltip(string text)
    {
        ImGuiLL.PushInfoFont();

        var textSize = ImGui.CalcTextSize(text);

        if (textSize.X > TOOLTIP_WINDOW_WIDTH)
            ImGui.SetNextWindowSize(new Vector2(TOOLTIP_WINDOW_WIDTH, 0.0f));
        else
            ImGui.SetNextWindowSize(new Vector2(textSize.X + Unit(20.0f), 0.0f));
        ImGui.BeginTooltip();
        ImGui.TextWrapped(text);
        ImGui.EndTooltip();
        ImGui.PopFont();
    }

    /// <summary>
    /// Contains the code for checking whether to show the tooltip. Should replace uses of the above
    /// function with this in most cases.
    /// </summary>
    public static void TooltipOnHover(string text)
    {
        if (!ImGui.IsItemHovered())
            return;
        Tooltip(text);
    }

    /// <summary>
    /// Begin a docked window. Must manually specify the position and size of the window. Used for
    /// toolbars and other things.
    /// </summary>
    public static bool BeginDocked(string name, Vector2 offset, Vector2 size, bool scrollbar=true, bool front=false)
    {
        var mainViewport = ImGui.GetMainViewport();

        if (size.X == 0)
            size.X = mainViewport.WorkSize.X - offset.X;
        if (size.Y == 0)
            size.Y = mainViewport.WorkSize.Y - offset.Y;

        ImGui.SetNextWindowPos(mainViewport.WorkPos + offset);
        ImGui.SetNextWindowSize(size);
        ImGui.SetNextWindowViewport(mainViewport.ID);

        ImGuiWindowFlags window_flags = 0
            | ImGuiWindowFlags.NoDocking
            | ImGuiWindowFlags.NoTitleBar
            | ImGuiWindowFlags.NoResize
            | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoSavedSettings
            | ImGuiWindowFlags.NoNavFocus
            ;

        if (!scrollbar)
            window_flags |= ImGuiWindowFlags.NoScrollbar;
        if (!front)
            window_flags |= ImGuiWindowFlags.NoBringToFrontOnFocus;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0);
        bool retval = ImGui.Begin(name, window_flags);
        ImGui.PopStyleVar();
        return retval;
    }

    /// <summary>
    /// A button which stays pressed down. Imitates the style of builtin ImGui buttons as closely as possible.
    /// </summary>
    public static bool ToggleImageButton(string name, ImTextureRef textureRef, Vector2 size, ref bool toggled)
    {
        // ImageButtons add FramePadding * 2 to size, so we do that too
        Vector2 framePadding = ImGui.GetStyle().FramePadding;
        Vector2 buttonSize = size + framePadding * 2;

        ImGui.BeginGroup();

        Vector2 startPos = ImGui.GetCursorScreenPos();
        bool clicked = ImGui.InvisibleButton("Btn: " + name, buttonSize);
        Vector2 finalPos = ImGui.GetCursorScreenPos();

        if (clicked)
            toggled = !toggled;
        bool hovered = ImGui.IsItemHovered();
        bool mouseDown = hovered && ImGui.IsMouseDown(ImGuiMouseButton.Left);

        // Draw rectangle background, imitating colors used by built-in buttons
        uint rectColor;
        if (hovered && !mouseDown)
            rectColor = ImGui.GetColorU32(ImGuiCol.ButtonHovered);
        else if (toggled || mouseDown)
            rectColor = ImGui.GetColorU32(ImGuiCol.ButtonActive);
        else
            rectColor = ImGui.GetColorU32(ImGuiCol.Button);

        ImGui.GetWindowDrawList().AddRectFilled(startPos, startPos + buttonSize, rectColor);

        ImGui.SetCursorScreenPos(startPos + framePadding);
        ImGui.Image(textureRef, size);

        ImGui.EndGroup();
        return clicked;
    }

    public static void ToggleImageButton(string name, ImTextureRef textureRef, Vector2 size, bool toggled, Action<bool> onToggled)
    {
        if (ToggleImageButton(name, textureRef, size, ref toggled))
            onToggled(toggled);
    }

    // ================================================================================
    // Custom widgets
    // ================================================================================

    class _HexEditorState
    {
        public uint currentFocusedID;
        public int currentFocusedByte = -1;
        public int forceFocusedByte = -1;
        public int enteredFirstDigit = -1;
        public bool forceRenderAll = false;
    }

    static _HexEditorState HexEditorState = new();

    public static int HexEditor(string name, Func<int, byte> readByte, Action<int, byte> writeByte,
                                 int numBytes, int startAddress = 0, Func<string, int?> addressEvaluator = null)
    {
        int bytesPerLine = 16;

        Helper.Assert(numBytes % bytesPerLine == 0);

        ImGui.BeginGroup();

        ImGui.PushFont(Top.MonoFont, 0.0f);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);

        var style = ImGui.GetStyle();

        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, Vector2.Zero);
        ImGui.PushStyleColor(ImGuiCol.Button, style.Colors[(int)ImGuiCol.WindowBg]);

        uint thisID = ImGui.GetID(name);

        var state = HexEditorState;

        /*
        int addressDigits = 4;
        StringBuilder headerLine = new StringBuilder(new string(' ', addressDigits + 1));
        for (int i = 0; i < bytesPerLine; i++)
        {
            if (i % 4 == 0)
                headerLine.Append($" {i:X2}");
            else
                headerLine.Append("   ");
        }

        ImGui.Text(headerLine.ToString());
        ImGui.Text(new string('-', addressDigits + 1 + 3 * bytesPerLine));
        */

        // Unselect bytes when doing stuff in other windows
        if (!ImGui.IsWindowFocused() && state.currentFocusedID == thisID)
        {
            state.currentFocusedID = 0;
        }

        bool thisWidgetFocused = state.currentFocusedID == thisID;

        void RenderRow(int row)
        {
            int rowStart = row * bytesPerLine;
            ImGui.Text($"{rowStart + startAddress:X4}:");

            for (int x = 0; x < bytesPerLine; x++)
            {
                int addr = rowStart + x;

                ImGui.SameLine();

                string spacing = " ";
                if (x % 8 == 0)
                {
                    spacing += " ";
                }

                ImGui.Text(spacing);
                ImGui.SameLine();

                if (thisWidgetFocused && state.forceFocusedByte == addr)
                {
                    state.currentFocusedByte = state.forceFocusedByte;
                    ImGui.SetKeyboardFocusHere();
                    state.forceFocusedByte = -1;
                    state.enteredFirstDigit = -1;
                }

                bool byteFocused = thisWidgetFocused && state.currentFocusedByte == addr;

                int shownValue = readByte(addr);
                if (byteFocused && state.enteredFirstDigit != -1)
                    shownValue = (readByte(addr) & 0xF) | (state.enteredFirstDigit << 4);

                Color bgColor = byteFocused ? Color.LightBlue : Color.White;
                Color textColor = byteFocused && state.enteredFirstDigit != -1 ? Color.Red
                    : Color.White;

                if (bgColor != Color.White)
                    PushButtonColor(bgColor.ToUInt());
                if (textColor != Color.White)
                    ImGui.PushStyleColor(ImGuiCol.Text, textColor);

                ImGui.Button($"{shownValue:X2}###{addr}");

                if (textColor != Color.White)
                    ImGui.PopStyleColor();
                if (bgColor != Color.White)
                    PopButtonColor();

                if (ImGui.IsItemFocused())
                {
                    // For handling multiple hex windows active at once
                    if (state.currentFocusedID != thisID)
                    {
                        state.currentFocusedID = thisID;
                        state.currentFocusedByte = -1;
                    }

                    // Determine if this was newly selected, if so we need to undo any previous input.
                    if (state.currentFocusedByte != addr)
                    {
                        state.enteredFirstDigit = -1;
                        state.currentFocusedByte = addr;
                    }

                    // Handle hex input
                    int num;
                    if ((num = HexInputKey()) != -1)
                    {
                        if (state.enteredFirstDigit != -1)
                        {
                            int value = (state.enteredFirstDigit << 4) + num;
                            writeByte(addr, (byte)value);
                            state.enteredFirstDigit = -1;
                            state.forceFocusedByte = addr + 1;
                            if (state.forceFocusedByte >= numBytes)
                                state.forceFocusedByte = -1;
                        }
                        else
                        {
                            state.enteredFirstDigit = num;
                        }
                    }

                    // Handle arrow key navigation. (We get up/down for free, but left/right need
                    // special case handling for moving between rows.)
                    if (ImGui.IsKeyPressed(ImGuiKey.LeftArrow) && addr > 0)
                    {
                        state.forceFocusedByte = addr - 1;
                    }
                    else if (ImGui.IsKeyPressed(ImGuiKey.RightArrow) && addr + 1 < numBytes)
                    {
                        state.forceFocusedByte = addr + 1;
                    }
                }
            }
        }

        // When doing "goto", render everything so that we can locate the focused item.
        if (thisWidgetFocused && state.forceRenderAll)
        {
            for (int r = 0; r < numBytes / bytesPerLine; r++)
            {
                RenderRow(r);
            }

            state.forceRenderAll = false;
        }
        // Otherwise, use ImGuiListClipper so we don't need to render lines outside the scroll area
        else
        {
            ImGuiListClipper clipper = new();
            clipper.Begin(numBytes / bytesPerLine);
            while (clipper.Step())
                for (int row = clipper.DisplayStart; row < clipper.DisplayEnd; row++)
                    RenderRow(row);
        }

        ImGui.PopStyleColor(1);
        ImGui.PopStyleVar();
        ImGui.PopStyleVar();
        ImGui.PopFont();

        ImGui.EndGroup();

        if (ImGui.IsWindowFocused() && ImGui.IsKeyChordPressed((int)(ImGuiKey.G | ImGuiKey.ModCtrl)))
        {
            string errorMessage = null;

            Modal.OpenModal("Goto Address", () =>
            {
                ImGui.Text("Jump to address...");

                ImGui.SetKeyboardFocusHere();

                string address = "";

                if (ImGui.InputText("##Address", ref address, 100, ImGuiInputTextFlags.EnterReturnsTrue))
                {
                    int addr = 0;

                    if (address.Length == 0)
                        return true;
                    else if (addressEvaluator != null)
                    {
                        int? res = addressEvaluator(address);
                        if (res == null)
                        {
                            errorMessage = $"Failed to parse address: {address}";
                            return false;
                        }
                        addr = (int)res;
                    }
                    else if (int.TryParse(address,
                        System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out addr))
                    {
                    }
                    else
                    {
                        errorMessage = $"Failed to parse address: {address}";
                        return false;
                    }

                    if (addr < 0 || addr >= numBytes)
                    {
                        errorMessage = $"Address out of range: {address} ({addr:X4})";
                        return false;
                    }
                    state.currentFocusedID = thisID;
                    state.forceFocusedByte = addr;
                    state.forceRenderAll = true;
                    return true;
                }

                if (errorMessage != null)
                    ImGui.Text(errorMessage);

                if (ImGui.IsKeyPressed(ImGuiKey.Escape))
                    return true;

                return false;
            });
        }

        if (!thisWidgetFocused)
            return -1;
        return state.currentFocusedByte;
    }

    // ================================================================================
    // Private methods
    // ================================================================================

    static int HexInputKey()
    {
        for (var i = ImGuiKey.Key0; i <= ImGuiKey.Key9; i++)
        {
            if (ImGui.IsKeyPressed(i))
                return i - ImGuiKey.Key0;
        }
        for (var i = ImGuiKey.A; i <= ImGuiKey.F; i++)
        {
            if (ImGui.IsKeyPressed(i))
                return i - ImGuiKey.A + 10;
        }

        return -1;
    }

    static void PushButtonColor(uint color)
    {
        ImGui.PushStyleColor(ImGuiCol.Button, color);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, color);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, color);
    }

    static void PopButtonColor()
    {
        ImGui.PopStyleColor(3);
    }
}

public enum ImGuiXCallback
{
    SetAlpha = 1,
    SetInterpolation = 2,
}
