using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using TKCode.Arc;
using TKCode.Arc.Editor;

namespace Octopus.App.Files.Code;

/// <summary>
/// NativeAOT-safe accessors for Arc's internal Monaco <see cref="CodeEditor"/> actions, cursor selections,
/// find widget state, go-to-line helper, gutter columns, and model decorations (using .NET 10/11
/// <see cref="UnsafeAccessorTypeAttribute"/> with zero reflection).
/// </summary>
internal static class CodeEditorInterop
{
    internal const string ActionStartFind = "actions.find";
    internal const string ActionStartFindReplace = "editor.action.startFindReplaceAction";
    internal const string ActionAddSelectionToNextFindMatch = "editor.action.addSelectionToNextFindMatch";
    internal const string ActionSelectAllOccurrences = "editor.action.selectHighlights";
    internal const string ActionInsertCursorAbove = "editor.action.insertCursorAbove";
    internal const string ActionInsertCursorBelow = "editor.action.insertCursorBelow";
    internal const string ActionRevealDefinition = "editor.action.revealDefinition";
    internal const string ActionRevealDeclaration = "editor.action.revealDeclaration";
    internal const string ActionGoToImplementation = "editor.action.goToImplementation";
    internal const string ActionGoToTypeDefinition = "editor.action.goToTypeDefinition";
    internal const string ActionGoToReferences = "editor.action.goToReferences";
    internal const string ActionPeekDefinition = "editor.action.peekDefinition";
    internal const string ActionPeekImplementation = "editor.action.peekImplementation";
    internal const string ActionRename = "editor.action.rename";
    internal const string ActionQuickFix = "editor.action.quickFix";
    internal const string ActionFormatDocument = "editor.action.formatDocument";
    internal const string ActionFormatSelection = "editor.action.formatSelection";
    internal const string ActionOrganizeImports = "editor.action.organizeImports";

    /// <summary>Stable decoration owner id reserved for Octopus debug paused-line decorations.</summary>
    internal const int DebugDecorationOwnerId = 9072;

    /// <summary>Stable decoration owner id reserved for Octopus inline AI ghost-text decorations.</summary>
    internal const int InlineCompletionDecorationOwnerId = 9073;

    /// <summary>Gutter column id for Octopus debug breakpoints.</summary>
    internal const string BreakpointGutterColumnId = "octopus.debug.breakpoints";

    /// <summary>Order below 0 places the column before line numbers (<c>IsBeforeLineNumbers == true</c>).</summary>
    internal const double BreakpointGutterColumnOrder = -150;

    internal const double BreakpointGutterColumnWidth = 18;

    /// <summary>Gutter column id for plugin decorations placed before line numbers.</summary>
    internal const string PluginBeforeGutterColumnId = "octopus.plugins.gutter.before";
    internal const double PluginBeforeGutterColumnOrder = -100;
    internal const double PluginBeforeGutterColumnWidth = 14;

    /// <summary>Gutter column id for plugin decorations placed after line numbers (flush at gutter right edge).</summary>
    internal const string PluginAfterGutterColumnId = "octopus.plugins.gutter.after";
    internal const double PluginAfterGutterColumnOrder = 500;
    internal const double PluginAfterGutterColumnWidth = 8;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetAction")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorAction, TKCode.Arc.Editor.Controls")]
    private static extern object? GetActionCore(CodeEditor editor, string id);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Run")]
    private static extern Task RunActionCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorAction, TKCode.Arc.Editor.Controls")] object action,
        object? args);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetSelection")]
    internal static extern TextSelection? GetSelection(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetSelections")]
    internal static extern IReadOnlyList<TextSelection> GetSelections(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SetSelection")]
    internal static extern void SetSelection(CodeEditor editor, TextSelection selection, string source);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SetSelections")]
    internal static extern void SetSelections(CodeEditor editor, IReadOnlyList<TextSelection> selections, string source);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "PushUndoStop")]
    private static extern bool PushUndoStopCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Commands.ReplaceCommand, TKCode.Arc.Editor")]
    private static extern object CreateReplaceCommandCore(TextRange range, string? text, bool insertsAutoWhitespace);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ExecuteCommand")]
    private static extern void ExecuteActionHostCommandCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Contrib.EditorActionHostExtensions, TKCode.Arc.Editor")] object? target,
        [UnsafeAccessorType("TKCode.Arc.Editor.Contrib.IEditorActionHost, TKCode.Arc.Editor")] object host,
        string source,
        [UnsafeAccessorType("TKCode.Arc.Editor.Commands.ICommand, TKCode.Arc.Editor")] object command);

    internal static bool ExecuteSingleEdit(
        CodeEditor editor,
        string source,
        TextRange range,
        string? text)
    {
        if (editor.IsReadOnly) return false;
        var command = CreateReplaceCommandCore(range, text, insertsAutoWhitespace: false);
        ExecuteActionHostCommandCore(null, editor, source, command);
        return true;
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GoToLine")]
    private static extern void GoToLineCore(
        [UnsafeAccessorType("TKCode.Arc.FoldingActions, TKCode.Arc.Editor.Controls")] object? target,
        CodeEditor editor,
        int? lineNumber);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Get")]
    [return: UnsafeAccessorType("TKCode.Arc.FindController, TKCode.Arc.Editor.Controls")]
    private static extern object? GetFindControllerCore(
        [UnsafeAccessorType("TKCode.Arc.FindController, TKCode.Arc.Editor.Controls")] object? target,
        CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Widget")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorFindWidget, TKCode.Arc.Editor.Controls")]
    private static extern object? GetFindWidgetCore(
        [UnsafeAccessorType("TKCode.Arc.FindController, TKCode.Arc.Editor.Controls")] object controller);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsRevealed")]
    private static extern bool IsWidgetRevealedCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorFindWidget, TKCode.Arc.Editor.Controls")] object widget);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsReplaceVisible")]
    private static extern bool IsWidgetReplaceVisibleCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorFindWidget, TKCode.Arc.Editor.Controls")] object widget);

    // ---- Gutter column & view hit-testing accessors ------------------------------------------------------------

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Gutter")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorGutter, TKCode.Arc.Editor.Controls")]
    private static extern object GetGutterCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")]
    private static extern object CreateGutterColumnCore(string id, double order, double width, bool isVisible);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Add")]
    private static extern IDisposable AddGutterColumnCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutter, TKCode.Arc.Editor.Controls")] object gutter,
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsBeforeLineNumbers")]
    private static extern bool GetGutterColumnIsBeforeLineNumbersCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Width")]
    private static extern double GetGutterColumnWidthCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_IsVisible")]
    private static extern void SetGutterColumnIsVisibleCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column,
        bool value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsVisible")]
    private static extern bool GetGutterColumnIsVisibleCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Cursor")]
    private static extern void SetGutterColumnCursorCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column,
        Cursor? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Invalidate")]
    private static extern void InvalidateGutterColumnCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorGutterColumn, TKCode.Arc.Editor.Controls")] object column);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_View")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorView, TKCode.Arc.Editor.Controls")]
    private static extern object? GetEditorViewCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_GutterLeadingPadding")]
    private static extern double GetGutterLeadingPaddingCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorView, TKCode.Arc.Editor.Controls")] object view);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_GutterWidth")]
    private static extern double GetGutterWidthCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorView, TKCode.Arc.Editor.Controls")] object view);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_GutterPadding")]
    private static extern double GetGutterPaddingCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorView, TKCode.Arc.Editor.Controls")] object view);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_OverviewRulerWidth")]
    private static extern double GetOverviewRulerWidthCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorView, TKCode.Arc.Editor.Controls")] object view);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetMouseTargetAt")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorMouseTarget, TKCode.Arc.Editor.Controls")]
    private static extern object GetMouseTargetAtCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorView, TKCode.Arc.Editor.Controls")] object view,
        Point point);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Detail")]
    private static extern string? GetMouseTargetDetailCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorMouseTarget, TKCode.Arc.Editor.Controls")] object target);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Position")]
    private static extern TextPosition? GetMouseTargetPositionCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorMouseTarget, TKCode.Arc.Editor.Controls")] object target);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetScrolledVisiblePosition")]
    private static extern (double Top, double Left, double Height)? GetScrolledVisiblePositionCore(CodeEditor editor, TextPosition position);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetTopForLineNumber")]
    private static extern double GetTopForLineNumberCore(CodeEditor editor, int lineNumber);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "add_DidLayoutChange")]
    private static extern void AddDidLayoutChangeCore(CodeEditor editor, Action<Size> handler);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "remove_DidLayoutChange")]
    private static extern void RemoveDidLayoutChangeCore(CodeEditor editor, Action<Size> handler);

    // ---- TextModel decoration accessors ------------------------------------------------------------------------

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Model")]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")]
    private static extern object? GetModelCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel+ModelDecorationsChangeAccessor, TKCode.Arc.Editor")]
    private static extern object CreateDecorationsAccessorCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")] object model,
        int ownerId);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")]
    private static extern object CreateDecorationOptionsCore(string description);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_IsWholeLine")]
    private static extern void SetDecorationIsWholeLineCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")] object options,
        bool value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ClassName")]
    private static extern void SetDecorationClassNameCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")] object options,
        string? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "AddDecoration")]
    private static extern string AddDecorationCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel+ModelDecorationsChangeAccessor, TKCode.Arc.Editor")] object accessor,
        TextRange range,
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")] object options);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RemoveAllDecorationsWithOwnerId")]
    private static extern void RemoveAllDecorationsWithOwnerIdCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")] object model,
        int ownerId);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetDecorationRange")]
    private static extern TextRange? GetDecorationRangeCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")] object model,
        string decorationId);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetLineContent")]
    private static extern string GetLineContentCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")] object model,
        int lineNumber);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetLineCount")]
    private static extern int GetLineCountCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")] object model);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetLineLength")]
    private static extern int GetLineLengthCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")] object model,
        int lineNumber);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetAlternativeVersionId")]
    private static extern int GetAlternativeVersionIdCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.TextModel, TKCode.Arc.Editor")] object model);

    // ---- Ghost-text & context-key accessors (Issue #73 P1) -----------------------------------------------------

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.GhostTextView, TKCode.Arc.Editor.Controls")]
    private static extern object CreateGhostTextViewCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationInjectedTextOptions, TKCode.Arc.Editor")]
    private static extern object CreateInjectedTextOptionsCore(string content);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_InlineClassName")]
    private static extern void SetInjectedInlineClassNameCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationInjectedTextOptions, TKCode.Arc.Editor")] object options,
        string? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_After")]
    private static extern void SetDecorationAfterCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")] object options,
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationInjectedTextOptions, TKCode.Arc.Editor")] object? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ShowIfCollapsed")]
    private static extern void SetDecorationShowIfCollapsedCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")] object options,
        bool value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_InlineClassName")]
    private static extern void SetDecorationInlineClassNameCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Model.ModelDecorationOptions, TKCode.Arc.Editor")] object options,
        string? value);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.GhostTextLinesControl, TKCode.Arc.Editor.Controls")]
    private static extern object CreateGhostTextLinesControlCore(
        CodeEditor editor,
        IReadOnlyList<string> lines,
        string? originalSuffix);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorViewZone, TKCode.Arc.Editor.Controls")]
    private static extern object CreateViewZoneCore();

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_AfterLineNumber")]
    private static extern void SetViewZoneAfterLineNumberCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorViewZone, TKCode.Arc.Editor.Controls")] object zone,
        int value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_HeightInLines")]
    private static extern void SetViewZoneHeightInLinesCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorViewZone, TKCode.Arc.Editor.Controls")] object zone,
        double? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Control")]
    private static extern void SetViewZoneControlCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorViewZone, TKCode.Arc.Editor.Controls")] object zone,
        Control? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ShowInHiddenAreas")]
    private static extern void SetViewZoneShowInHiddenAreasCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorViewZone, TKCode.Arc.Editor.Controls")] object zone,
        bool value);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditor+ZoneAccessor, TKCode.Arc.Editor.Controls")]
    private static extern object CreateZoneAccessorCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "AddZone")]
    private static extern string AddZoneCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditor+ZoneAccessor, TKCode.Arc.Editor.Controls")] object accessor,
        [UnsafeAccessorType("TKCode.Arc.CodeEditorViewZone, TKCode.Arc.Editor.Controls")] object zone);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RemoveZone")]
    private static extern void RemoveZoneCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditor+ZoneAccessor, TKCode.Arc.Editor.Controls")] object accessor,
        string id);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_RemovedWhitespaceIds")]
    private static extern List<string>? GetRemovedWhitespaceIdsCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditor+ZoneAccessor, TKCode.Arc.Editor.Controls")] object accessor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ApplyViewZones")]
    private static extern void ApplyViewZonesCore(CodeEditor editor, List<string>? removedWhitespaceIds);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LayoutWidgets")]
    private static extern void LayoutWidgetsCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ContextKeyService")]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Platform.ContextKeyService, TKCode.Arc.Editor")]
    private static extern object? GetContextKeyServiceCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetContextKeyValue")]
    private static extern object? GetContextKeyValueCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Platform.AbstractContextKeyService, TKCode.Arc.Editor")] object service,
        string key);

    // ---- Public internal wrappers ------------------------------------------------------------------------------

    internal static bool RunAction(CodeEditor editor, string actionId)
    {
        var action = GetActionCore(editor, actionId);
        if (action is null) return false;
        _ = RunActionCore(action, null);
        return true;
    }

    internal static void GoToLine(CodeEditor editor, int lineNumber) =>
        GoToLineCore(null, editor, lineNumber);

    internal static bool IsFindWidgetRevealed(CodeEditor editor)
    {
        var controller = GetFindControllerCore(null, editor);
        if (controller is null) return false;
        var widget = GetFindWidgetCore(controller);
        return widget is not null && IsWidgetRevealedCore(widget);
    }

    internal static bool IsFindReplaceVisible(CodeEditor editor)
    {
        var controller = GetFindControllerCore(null, editor);
        if (controller is null) return false;
        var widget = GetFindWidgetCore(controller);
        return widget is not null && IsWidgetReplaceVisibleCore(widget);
    }

    internal static GutterColumnHandle RegisterBreakpointGutterColumn(CodeEditor editor, bool isVisible) =>
        RegisterGutterColumn(editor, BreakpointGutterColumnId, BreakpointGutterColumnOrder, BreakpointGutterColumnWidth, isVisible, new Cursor(StandardCursorType.Hand));

    internal static GutterColumnHandle RegisterGutterColumn(
        CodeEditor editor,
        string id,
        double order,
        double width,
        bool isVisible,
        Cursor? cursor = null)
    {
        var gutter = GetGutterCore(editor);
        var column = CreateGutterColumnCore(id, order, width, isVisible);
        if (cursor is not null) SetGutterColumnCursorCore(column, cursor);
        var registration = AddGutterColumnCore(gutter, column);
        return new GutterColumnHandle(column, registration);
    }

    internal static Control? GetEditorView(CodeEditor editor) => GetEditorViewCore(editor) as Control;

    internal static double GetGutterLeadingPadding(CodeEditor editor)
    {
        var view = GetEditorViewCore(editor);
        return view is null ? 0 : GetGutterLeadingPaddingCore(view);
    }

    internal static double GetGutterWidth(CodeEditor editor)
    {
        var view = GetEditorViewCore(editor);
        return view is null ? 0 : GetGutterWidthCore(view);
    }

    internal static double GetGutterPadding(CodeEditor editor)
    {
        var view = GetEditorViewCore(editor);
        return view is null ? 0 : GetGutterPaddingCore(view);
    }

    internal static double GetOverviewRulerWidth(CodeEditor editor)
    {
        var view = GetEditorViewCore(editor);
        return view is null ? 0 : GetOverviewRulerWidthCore(view);
    }

    internal static int GetModelLineCount(CodeEditor editor)
    {
        var model = GetModelCore(editor);
        return model is null ? 0 : GetLineCountCore(model);
    }

    internal static int GetModelDisplayLineCount(CodeEditor editor)
    {
        var model = GetModelCore(editor);
        if (model is null) return 0;
        var count = GetLineCountCore(model);
        if (count <= 0) return 0;
        return GetLineLengthCore(model, count) == 0 ? count - 1 : count;
    }

    internal static int? GetModelAlternativeVersionId(CodeEditor editor)
    {
        var model = GetModelCore(editor);
        return model is null ? null : GetAlternativeVersionIdCore(model);
    }

    internal static int GetModelLineLength(CodeEditor editor, int lineNumber)
    {
        var model = GetModelCore(editor);
        if (model is null || lineNumber < 1) return 0;
        var count = GetLineCountCore(model);
        return lineNumber > count ? 0 : GetLineLengthCore(model, lineNumber);
    }

    internal static string GetModelLineContent(CodeEditor editor, int lineNumber)
    {
        var model = GetModelCore(editor);
        if (model is null || lineNumber < 1) return "";
        var count = GetLineCountCore(model);
        return lineNumber > count ? "" : GetLineContentCore(model, lineNumber);
    }

    internal static (int LineCount, int StartLine, string[] Lines) GetModelLinesInRange(CodeEditor editor, int startLine, int endLine)
    {
        var model = GetModelCore(editor);
        if (model is null) return (0, 1, []);
        var count = GetLineCountCore(model);
        if (count <= 0) return (0, 1, []);
        var from = Math.Clamp(startLine, 1, count);
        var to = Math.Clamp(endLine, from, count);
        var lines = new string[to - from + 1];
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = GetLineContentCore(model, from + i);
        }
        return (count, from, lines);
    }

    internal static bool ExecuteEdits(CodeEditor editor, string source, IReadOnlyList<(TextRange Range, string Text)> edits, bool pushUndoStop)
    {
        if (editor.IsReadOnly || edits.Count == 0) return false;
        var model = GetModelCore(editor);
        if (model is null) return false;
        if (pushUndoStop) _ = PushUndoStopCore(editor);
        // Apply edits in reverse document order so earlier ranges stay valid without shifting.
        var ordered = edits
            .OrderByDescending(e => e.Range.StartLineNumber)
            .ThenByDescending(e => e.Range.StartColumn)
            .ToList();
        foreach (var (rawRange, text) in ordered)
        {
            var lineCount = Math.Max(1, GetLineCountCore(model));
            var sl = Math.Clamp(rawRange.StartLineNumber, 1, lineCount);
            var el = Math.Clamp(rawRange.EndLineNumber, sl, lineCount);
            var startMaxCol = GetLineContentCore(model, sl).Length + 1;
            var endMaxCol = GetLineContentCore(model, el).Length + 1;
            var sc = Math.Clamp(rawRange.StartColumn, 1, startMaxCol);
            var ec = Math.Clamp(rawRange.EndColumn, sl == el ? sc : 1, endMaxCol);
            var clampedRange = new TextRange(sl, sc, el, ec);
            var command = CreateReplaceCommandCore(clampedRange, text, insertsAutoWhitespace: false);
            ExecuteActionHostCommandCore(null, editor, source, command);
        }
        if (pushUndoStop) _ = PushUndoStopCore(editor);
        return true;
    }

    internal static bool TryHitTestBreakpointGutter(CodeEditor editor, PointerEventArgs e, out int modelLineNumber) =>
        TryHitTestGutterColumn(editor, e, BreakpointGutterColumnId, out modelLineNumber);

    internal static bool TryHitTestGutterColumn(CodeEditor editor, PointerEventArgs e, string columnId, out int modelLineNumber)
    {
        modelLineNumber = 0;
        if (GetEditorViewCore(editor) is not Control view) return false;
        var point = e.GetPosition(view);
        var target = GetMouseTargetAtCore(view, point);
        if (!string.Equals(GetMouseTargetDetailCore(target), columnId, StringComparison.Ordinal))
        {
            return false;
        }
        var position = GetMouseTargetPositionCore(target);
        if (position is not { LineNumber: >= 1 } pos) return false;
        modelLineNumber = pos.LineNumber;
        return true;
    }

    internal static double GetTopForLineNumber(CodeEditor editor, int lineNumber)
    {
        if (lineNumber < 1) return 0;
        try
        {
            return GetTopForLineNumberCore(editor, lineNumber);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    internal static (double Top, double Left, double Height)? GetScrolledLinePosition(CodeEditor editor, int lineNumber, int column = 1)
    {
        if (lineNumber < 1) return null;
        try
        {
            return GetScrolledVisiblePositionCore(editor, new TextPosition(lineNumber, Math.Max(1, column)));
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static PluginViewZoneHost CreatePluginViewZoneHost(CodeEditor editor) => new(editor);

    internal static void SubscribeDidLayoutChange(CodeEditor editor, Action<Size> handler) =>
        AddDidLayoutChangeCore(editor, handler);

    internal static void UnsubscribeDidLayoutChange(CodeEditor editor, Action<Size> handler) =>
        RemoveDidLayoutChangeCore(editor, handler);

    internal static string? SetPausedLineDecoration(CodeEditor editor, int? lineNumber)
    {
        var model = GetModelCore(editor);
        if (model is null) return null;
        RemoveAllDecorationsWithOwnerIdCore(model, DebugDecorationOwnerId);
        if (lineNumber is not { } line || line < 1) return null;

        var options = CreateDecorationOptionsCore("octopus-debug-paused-line");
        SetDecorationIsWholeLineCore(options, true);
        SetDecorationClassNameCore(options, "octopus-debug-paused-line");
        var accessor = CreateDecorationsAccessorCore(model, DebugDecorationOwnerId);
        return AddDecorationCore(accessor, new TextRange(line, 1, line, 1), options);
    }

    internal static TextRange? GetDecorationRange(CodeEditor editor, string? decorationId)
    {
        if (string.IsNullOrEmpty(decorationId)) return null;
        var model = GetModelCore(editor);
        return model is null ? null : GetDecorationRangeCore(model, decorationId);
    }

    internal static bool HasInlineCompletionWidgetConflict(CodeEditor editor)
    {
        var contextKeys = GetContextKeyServiceCore(editor);
        if (contextKeys is null) return false;
        return IsContextKeyTrue(contextKeys, "suggestWidgetVisible")
            || IsContextKeyTrue(contextKeys, "inSnippetMode")
            || IsContextKeyTrue(contextKeys, "renameInputVisible")
            || IsContextKeyTrue(contextKeys, "findWidgetVisible")
            || IsContextKeyTrue(contextKeys, "codeActionMenuVisible")
            || IsContextKeyTrue(contextKeys, "parameterHintsVisible");
    }

    private static bool IsContextKeyTrue(object contextKeys, string key) =>
        GetContextKeyValueCore(contextKeys, key) is true;

    internal static GhostTextHost CreateGhostTextHost(CodeEditor editor) => new(editor);

    internal sealed class GhostTextHost : IDisposable
    {
        private readonly CodeEditor _editor;
        private readonly IDisposable _styleRegistration;
        private string? _zoneId;
        private int _disposed;

        public GhostTextHost(CodeEditor editor)
        {
            _editor = editor;
            // Constructing GhostTextView registers "ghost-text-decoration" and "ghost-text-hidden"
            // using Arc's active theme tokens and disposes them cleanly when this host is disposed.
            _styleRegistration = (IDisposable)CreateGhostTextViewCore(editor);
        }

        public void Show(int lineNumber, int column, string? text)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            Clear();
            if (string.IsNullOrEmpty(text) || lineNumber < 1 || column < 1) return;

            var model = GetModelCore(_editor);
            if (model is null) return;
            var lineCount = GetLineCountCore(model);
            if (lineNumber > lineCount) return;

            var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            var lines = normalized.Split('\n');
            var lineContent = GetLineContentCore(model, lineNumber);
            var clampedCol = Math.Clamp(column, 1, lineContent.Length + 1);
            var accessor = CreateDecorationsAccessorCore(model, InlineCompletionDecorationOwnerId);

            if (lines[0].Length > 0)
            {
                var injected = CreateInjectedTextOptionsCore(lines[0]);
                SetInjectedInlineClassNameCore(injected, "ghost-text-decoration");
                var opts = CreateDecorationOptionsCore("octopus-inline-completion");
                SetDecorationAfterCore(opts, injected);
                SetDecorationShowIfCollapsedCore(opts, true);
                AddDecorationCore(accessor, new TextRange(lineNumber, clampedCol, lineNumber, clampedCol), opts);
            }

            if (lines.Length > 1)
            {
                string? originalSuffix = null;
                if (clampedCol <= lineContent.Length)
                {
                    originalSuffix = lineContent[(clampedCol - 1)..];
                    var hideOpts = CreateDecorationOptionsCore("octopus-inline-completion-hidden");
                    SetDecorationInlineClassNameCore(hideOpts, "ghost-text-hidden");
                    AddDecorationCore(accessor, new TextRange(lineNumber, clampedCol, lineNumber, lineContent.Length + 1), hideOpts);
                }

                var extraLines = new string[lines.Length - 1];
                Array.Copy(lines, 1, extraLines, 0, extraLines.Length);
                var linesControl = (Control)CreateGhostTextLinesControlCore(_editor, extraLines, originalSuffix);
                var zone = CreateViewZoneCore();
                SetViewZoneAfterLineNumberCore(zone, lineNumber);
                SetViewZoneHeightInLinesCore(zone, extraLines.Length);
                SetViewZoneControlCore(zone, linesControl);
                SetViewZoneShowInHiddenAreasCore(zone, true);

                var zoneAccessor = CreateZoneAccessorCore(_editor);
                _zoneId = AddZoneCore(zoneAccessor, zone);
                ApplyViewZonesCore(_editor, GetRemovedWhitespaceIdsCore(zoneAccessor));
                LayoutWidgetsCore(_editor);
            }
        }

        public void Clear()
        {
            var model = GetModelCore(_editor);
            if (model is not null)
            {
                RemoveAllDecorationsWithOwnerIdCore(model, InlineCompletionDecorationOwnerId);
            }
            if (_zoneId is { } zoneId)
            {
                _zoneId = null;
                var zoneAccessor = CreateZoneAccessorCore(_editor);
                RemoveZoneCore(zoneAccessor, zoneId);
                ApplyViewZonesCore(_editor, GetRemovedWhitespaceIdsCore(zoneAccessor));
                LayoutWidgetsCore(_editor);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Clear(); } catch (Exception) { }
            _styleRegistration.Dispose();
        }
    }

    internal sealed class PluginViewZoneHost(CodeEditor editor) : IDisposable
    {
        private readonly Dictionary<string, string> _zoneIds = new(StringComparer.Ordinal);
        private int _disposed;

        public void SetZone(string key, int afterLineNumber, double heightInLines, Control control)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var accessor = CreateZoneAccessorCore(editor);
            if (_zoneIds.TryGetValue(key, out var existingId))
            {
                RemoveZoneCore(accessor, existingId);
            }

            var zone = CreateViewZoneCore();
            SetViewZoneAfterLineNumberCore(zone, Math.Max(0, afterLineNumber));
            SetViewZoneHeightInLinesCore(zone, Math.Clamp(heightInLines, 1, 24));
            SetViewZoneControlCore(zone, control);
            SetViewZoneShowInHiddenAreasCore(zone, true);

            var newId = AddZoneCore(accessor, zone);
            _zoneIds[key] = newId;
            ApplyViewZonesCore(editor, GetRemovedWhitespaceIdsCore(accessor));
            LayoutWidgetsCore(editor);
        }

        public void RemoveZone(string key)
        {
            if (!_zoneIds.Remove(key, out var existingId)) return;
            var accessor = CreateZoneAccessorCore(editor);
            RemoveZoneCore(accessor, existingId);
            ApplyViewZonesCore(editor, GetRemovedWhitespaceIdsCore(accessor));
            LayoutWidgetsCore(editor);
        }

        public void ClearAll()
        {
            if (_zoneIds.Count == 0) return;
            var accessor = CreateZoneAccessorCore(editor);
            foreach (var id in _zoneIds.Values)
            {
                RemoveZoneCore(accessor, id);
            }
            _zoneIds.Clear();
            ApplyViewZonesCore(editor, GetRemovedWhitespaceIdsCore(accessor));
            LayoutWidgetsCore(editor);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { ClearAll(); } catch (Exception) { }
        }
    }

    internal sealed class GutterColumnHandle(object column, IDisposable registration) : IDisposable
    {
        private int _disposed;

        public bool IsBeforeLineNumbers => GetGutterColumnIsBeforeLineNumbersCore(column);
        public double Width => GetGutterColumnWidthCore(column);
        public bool IsVisible
        {
            get => GetGutterColumnIsVisibleCore(column);
            set
            {
                if (GetGutterColumnIsVisibleCore(column) != value)
                {
                    SetGutterColumnIsVisibleCore(column, value);
                }
            }
        }

        public void SetCursor(Cursor? cursor) => SetGutterColumnCursorCore(column, cursor);

        public void Invalidate() => InvalidateGutterColumnCore(column);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            registration.Dispose();
        }
    }

    // ---- ActionHost bridge (cross-file Go to Definition / Peek / WorkspaceEdit / CodeLens commands) ----

    internal readonly record struct WorkspaceTextEditEntry(Uri Resource, TextRange Range, string Text);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ActionHost")]
    [return: UnsafeAccessorType("TKCode.Arc.CodeEditorActionHost, TKCode.Arc.Editor.Controls")]
    private static extern object GetActionHostCore(CodeEditor editor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Resource")]
    private static extern Uri GetOpenRequestResourceCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorOpenRequest, TKCode.Arc.Editor.Controls")] object request);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Selection")]
    private static extern TextRange? GetOpenRequestSelectionCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorOpenRequest, TKCode.Arc.Editor.Controls")] object request);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_SideBySide")]
    private static extern bool GetOpenRequestSideBySideCore(
        [UnsafeAccessorType("TKCode.Arc.CodeEditorOpenRequest, TKCode.Arc.Editor.Controls")] object request);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Id")]
    private static extern string GetLanguageCommandIdCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Languages.LanguageCommand, TKCode.Arc.Editor")] object command);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Arguments")]
    private static extern IReadOnlyList<object>? GetLanguageCommandArgumentsCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Languages.LanguageCommand, TKCode.Arc.Editor")] object command);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Edits")]
    private static extern System.Collections.IEnumerable GetWorkspaceEditEntriesCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Languages.WorkspaceEdit, TKCode.Arc.Editor")] object edit);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Resource")]
    private static extern Uri GetWorkspaceTextEditResourceCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Languages.WorkspaceTextEdit, TKCode.Arc.Editor")] object edit);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_TextEdit")]
    [return: UnsafeAccessorType("TKCode.Arc.Editor.Languages.TextEdit, TKCode.Arc.Editor")]
    private static extern object GetWorkspaceTextEditBodyCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Languages.WorkspaceTextEdit, TKCode.Arc.Editor")] object edit);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Range")]
    private static extern TextRange GetTextEditRangeCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Languages.TextEdit, TKCode.Arc.Editor")] object textEdit);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Text")]
    private static extern string GetTextEditTextCore(
        [UnsafeAccessorType("TKCode.Arc.Editor.Languages.TextEdit, TKCode.Arc.Editor")] object textEdit);

    private static readonly Type? WorkspaceTextEditType =
        typeof(TextRange).Assembly.GetType("TKCode.Arc.Editor.Languages.WorkspaceTextEdit");

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "TKCode.Arc.CodeEditorActionHost public properties are preserved by direct CodeEditor reference.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = "Delegate.CreateDelegate binds contravariant handlers to closed delegate types already rooted in TKCode.Arc.Editor.Controls.")]
    internal static void AttachActionHost(
        CodeEditor editor,
        Func<Uri, TextRange?, bool, Task<bool>> openCodeEditor,
        Func<IReadOnlyList<WorkspaceTextEditEntry>, Task<bool>> applyWorkspaceEdit,
        Func<string, IReadOnlyList<object>?, Task> executeCommand)
    {
        try
        {
            var host = GetActionHostCore(editor);
            var hostType = host.GetType();
            var adapter = new ActionHostDelegateAdapter(openCodeEditor, applyWorkspaceEdit, executeCommand);

            if (hostType.GetProperty("OpenCodeEditor") is { SetMethod: { } setOpen } openProp)
            {
                var del = Delegate.CreateDelegate(openProp.PropertyType, adapter, ActionHostDelegateAdapter.OpenMethod);
                setOpen.Invoke(host, [del]);
            }
            if (hostType.GetProperty("ApplyWorkspaceEdit") is { SetMethod: { } setApply } applyProp)
            {
                var del = Delegate.CreateDelegate(applyProp.PropertyType, adapter, ActionHostDelegateAdapter.ApplyMethod);
                setApply.Invoke(host, [del]);
            }
            if (hostType.GetProperty("ExecuteCommand") is { SetMethod: { } setExec } execProp)
            {
                var del = Delegate.CreateDelegate(execProp.PropertyType, adapter, ActionHostDelegateAdapter.ExecuteMethod);
                setExec.Invoke(host, [del]);
            }
        }
        catch (Exception)
        {
            // Keep the editor usable if a future TKCode.Arc version changes internal ActionHost shape.
        }
    }

    private sealed class ActionHostDelegateAdapter(
        Func<Uri, TextRange?, bool, Task<bool>> openCodeEditor,
        Func<IReadOnlyList<WorkspaceTextEditEntry>, Task<bool>> applyWorkspaceEdit,
        Func<string, IReadOnlyList<object>?, Task> executeCommand)
    {
        public static readonly MethodInfo OpenMethod = typeof(ActionHostDelegateAdapter).GetMethod(nameof(HandleOpenAsync))!;
        public static readonly MethodInfo ApplyMethod = typeof(ActionHostDelegateAdapter).GetMethod(nameof(HandleApplyAsync))!;
        public static readonly MethodInfo ExecuteMethod = typeof(ActionHostDelegateAdapter).GetMethod(nameof(HandleExecuteAsync))!;

        public Task<bool> HandleOpenAsync(object request)
        {
            var uri = GetOpenRequestResourceCore(request);
            var selection = GetOpenRequestSelectionCore(request);
            var sideBySide = GetOpenRequestSideBySideCore(request);
            return openCodeEditor(uri, selection, sideBySide);
        }

        public Task<bool> HandleApplyAsync(object workspaceEdit)
        {
            var entries = new List<WorkspaceTextEditEntry>();
            foreach (var item in GetWorkspaceEditEntriesCore(workspaceEdit))
            {
                if (item is null) continue;
                if (WorkspaceTextEditType is not null && !WorkspaceTextEditType.IsInstanceOfType(item)) continue;
                var resource = GetWorkspaceTextEditResourceCore(item);
                var body = GetWorkspaceTextEditBodyCore(item);
                var range = GetTextEditRangeCore(body);
                var text = GetTextEditTextCore(body) ?? "";
                entries.Add(new WorkspaceTextEditEntry(resource, range, text));
            }
            return applyWorkspaceEdit(entries);
        }

        public Task HandleExecuteAsync(object command)
        {
            var id = GetLanguageCommandIdCore(command);
            var args = GetLanguageCommandArgumentsCore(command);
            return executeCommand(id, args);
        }
    }
}
