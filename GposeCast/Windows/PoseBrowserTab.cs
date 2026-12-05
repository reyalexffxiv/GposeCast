using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using GposeCast.Models;
using GposeCast.Services;

namespace GposeCast.Windows;

/// <summary>
/// Compact Pose Browser tab. Browsing is rendered on GPose Cast's private CharaView actor; only Apply touches the world actor.
/// </summary>
internal sealed class PoseBrowserTab
{
    private readonly PoseCatalogService catalog;
    private readonly PoseLibraryStateService libraryState;
    private readonly PosePreviewSessionService preview;
    private readonly CharaViewPreviewService viewport;
    private readonly CastGroupService castGroup;
    private readonly ActorScannerService actorScanner;
    private readonly FileDialogManager fileDialogs = new();
    private readonly HashSet<string> expandedFolderRelativePaths = new(StringComparer.OrdinalIgnoreCase);

    private string searchText = string.Empty;
    private string? selectedPosePath;
    private string? selectedFolderRelativePath;
    private string observedLibraryRoot = string.Empty;
    private bool previewRightDragActive;
    private bool previewExpanded;

    private string? renamePoseRelativePath;
    private string renamePoseName = string.Empty;
    private string renameError = string.Empty;
    private bool renamePopupRequested;

    public PoseBrowserTab(
        PoseCatalogService catalog,
        PoseLibraryStateService libraryState,
        PosePreviewSessionService preview,
        CharaViewPreviewService viewport,
        CastGroupService castGroup,
        ActorScannerService actorScanner)
    {
        this.catalog = catalog;
        this.libraryState = libraryState;
        this.preview = preview;
        this.viewport = viewport;
        this.castGroup = castGroup;
        this.actorScanner = actorScanner;
    }

    public void Draw()
    {
        SyncLibraryRoot();
        DrawLibraryHeader();
        ImGui.Spacing();
        DrawSearchAndStatus();
        ImGui.Spacing();
        DrawPreviewBar();
        ImGui.Spacing();
        DrawBrowserArea();
        DrawRenamePopup();

        // Keep the private CharaView preview in its own borderless companion window.
        // It is positioned flush against the Pose Browser without coupling GPose Cast to Ktisis internals.
        DrawCompanionPreview();
    }

    /// <summary>Draws file-dialog windows even if the user changes tabs after opening the picker.</summary>
    public void DrawDialogs() => fileDialogs.Draw();

    private void DrawLibraryHeader()
    {
        ImGui.TextUnformatted("Pose library");

        var root = catalog.RootFolder;
        if (string.IsNullOrWhiteSpace(root))
        {
            ImGui.TextDisabled("No folder selected.");
        }
        else
        {
            var available = ImGui.GetContentRegionAvail().X;
            var buttonSpace = 145f * ImGuiHelpers.GlobalScale;
            ImGui.SetNextItemWidth(Math.Max(90f * ImGuiHelpers.GlobalScale, available - buttonSpace));
            ImGui.InputText("##PoseLibraryPath", ref root, 1024, ImGuiInputTextFlags.ReadOnly);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(catalog.RootFolder);

            ImGui.SameLine();
            if (ImGui.Button("Change"))
                OpenFolderPicker();

            ImGui.SameLine();
            if (ImGui.Button("Refresh"))
                catalog.Refresh();
        }

        if (string.IsNullOrWhiteSpace(catalog.RootFolder) && ImGui.Button("Choose pose folder"))
            OpenFolderPicker();
    }

    private void DrawSearchAndStatus()
    {
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##PoseSearch", "Search poses...", ref searchText, 256);

        if (catalog.StatusIsError && !string.IsNullOrWhiteSpace(catalog.StatusMessage))
            ImGui.TextColored(new Vector4(1f, 0.45f, 0.4f, 1f), catalog.StatusMessage);
    }

    private void DrawPreviewBar()
    {
        var actors = BuildActorChoices();
        SyncActorSelection(actors);

        // Actor selection belongs to GPose Cast. CharaView consumes that same Cast > Picked actor
        // independently of whichever posing plugin is eventually used for Apply.
        viewport.RequestActor(actors.FirstOrDefault(preview.IsActorSelected));

        ImGui.TextUnformatted("Actor:");
        ImGui.SameLine();

        var applyWidth = ImGui.CalcTextSize("Apply").X + ImGui.GetStyle().FramePadding.X * 2f;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var reserveForButtons = applyWidth + spacing * 2f;
        var comboWidth = Math.Max(110f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - reserveForButtons);
        ImGui.SetNextItemWidth(comboWidth);

        var comboLabel = preview.HasSelectedActor
            ? preview.SelectedActorDisplayName
            : actors.Count == 0 ? "No picked actors" : "Select actor...";

        using (ImRaii.Disabled(actors.Count == 0))
        {
            if (ImGui.BeginCombo("##PoseActorPicker", comboLabel))
            {
                foreach (var actor in actors)
                {
                    var selected = preview.IsActorSelected(actor);
                    if (ImGui.Selectable($"{actor.DisplayName}##pose-actor-{actor.Key.GameObjectId}-{actor.Key.ObjectIndex}", selected))
                        preview.RequestActorSelection(actor);

                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Actors come from Cast > Picked. When you use Isolate, this is the cast GPose Cast keeps visible.");

        ImGui.SameLine();
        using (ImRaii.Disabled(!preview.CanApply))
        {
            if (ImGui.Button("Apply"))
                preview.RequestApply();
        }

        if (preview.StatusIsError && !string.IsNullOrWhiteSpace(preview.StatusMessage))
            ImGui.TextColored(new Vector4(1f, 0.45f, 0.4f, 1f), preview.StatusMessage);
    }

    /// <summary>
    /// Builds the Pose Browser actor list from the existing Cast picked group. Each picked snapshot
    /// is resolved back to a live GPose actor so stale world/object-table rows are never sent to Brio.
    /// </summary>
    private IReadOnlyList<ActorEntry> BuildActorChoices()
    {
        var actors = new List<ActorEntry>();

        foreach (var picked in castGroup.PickedActors)
        {
            var live = actorScanner.ResolvePoseActor(picked);
            if (live is null)
                continue;

            if (!string.IsNullOrWhiteSpace(picked.DisplayAlias) && string.IsNullOrWhiteSpace(live.Name))
                live = live.WithDisplayAlias(picked.DisplayAlias);

            if (actors.Any(existing => existing.Key.Equals(live.Key)))
                continue;

            actors.Add(live);
        }

        return actors
            .OrderByDescending(actor => actor.IsLocalPlayer)
            .ThenBy(actor => actor.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Keeps the picker consistent with Cast > Picked. A single available actor is auto-selected;
    /// removing the selected actor only changes the private preview target because world actors are untouched.
    /// </summary>
    private void SyncActorSelection(IReadOnlyList<ActorEntry> actors)
    {
        if (actors.Count == 0)
        {
            if (preview.HasSelectedActor)
                preview.RequestActorSelection(null);
            return;
        }

        if (!preview.HasSelectedActor)
        {
            if (actors.Count == 1)
                preview.RequestActorSelection(actors[0]);
            return;
        }

        if (actors.Any(preview.IsActorSelected))
            return;

        preview.RequestActorSelection(actors.Count == 1 ? actors[0] : null);
    }

    private void DrawBrowserArea()
    {
        using var browser = ImRaii.Child("PoseLibraryTree", Vector2.Zero, true);
        if (!browser)
            return;

        var searchResults = GetSearchResults();
        if (searchResults is not null)
        {
            DrawSearchTree(searchResults);
            return;
        }

        DrawVirtualPoseGroup("★ Favourites", libraryState.GetFavouritePoses(), "favourites");
        DrawVirtualPoseGroup("Recently Used", libraryState.GetRecentPoses(), "recent");
        DrawAllPosesTree();
    }

    private void DrawVirtualPoseGroup(string label, IReadOnlyList<PoseEntry> poses, string scope)
    {
        var flags = ImGuiTreeNodeFlags.SpanAvailWidth |
                    ImGuiTreeNodeFlags.OpenOnArrow |
                    ImGuiTreeNodeFlags.OpenOnDoubleClick;
        if (poses.Count == 0)
            flags |= ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen;

        var open = ImGui.TreeNodeEx($"{label} ({poses.Count})##virtual-{scope}", flags);

        if (string.Equals(scope, "recent", StringComparison.Ordinal))
            DrawRecentGroupContextMenu(poses.Count);

        if (poses.Count == 0 || !open)
            return;

        foreach (var pose in poses)
            DrawPoseLeaf(pose, scope, showLocationOnHover: true);

        ImGui.TreePop();
    }

    private void DrawRecentGroupContextMenu(int recentCount)
    {
        if (!ImGui.BeginPopupContextItem("##recent-group-context"))
            return;

        using (ImRaii.Disabled(recentCount == 0))
        {
            if (ImGui.MenuItem("Clear Recently Used"))
                libraryState.ClearRecent();
        }

        ImGui.EndPopup();
    }

    private void DrawAllPosesTree()
    {
        var flags = ImGuiTreeNodeFlags.SpanAvailWidth |
                    ImGuiTreeNodeFlags.DefaultOpen |
                    ImGuiTreeNodeFlags.OpenOnArrow |
                    ImGuiTreeNodeFlags.OpenOnDoubleClick;
        var open = ImGui.TreeNodeEx($"All Poses ({catalog.Poses.Count})##all-poses", flags);
        if (!open)
            return;

        DrawFolderContents(catalog.RootNode, null, "all-root", flattenTopLevelContainers: true);

        ImGui.TreePop();
    }

    private void DrawSearchTree(IReadOnlyList<PoseEntry> searchResults)
    {
        ImGui.TextDisabled($"Search results ({searchResults.Count})");
        if (searchResults.Count == 0)
            return;

        var folderCounts = BuildSearchFolderCounts(searchResults);
        DrawFolderContents(catalog.RootNode, folderCounts, "search-root", flattenTopLevelContainers: true);
    }

    /// <summary>
    /// Renders one folder's visible children. Filesystem folders that contain exactly one pose are
    /// presentation-only noise, so their single pose is promoted into the parent without changing disk layout.
    /// </summary>
    private void DrawFolderContents(
        PoseFolderNode folder,
        IReadOnlyDictionary<string, int>? searchFolderCounts,
        string scope,
        bool flattenTopLevelContainers = false)
    {
        var searchActive = searchFolderCounts is not null;

        foreach (var pose in folder.DirectPoses.Where(entry => !searchActive || entry.MatchesSearch(searchText)))
            DrawPoseLeaf(pose, scope);

        foreach (var child in folder.Children)
        {
            if (searchActive && searchFolderCounts!.GetValueOrDefault(child.RelativePath) == 0)
                continue;

            if (flattenTopLevelContainers && ShouldFlattenTopLevelContainer(child))
            {
                DrawFolderContents(child, searchFolderCounts, $"promoted-{child.RelativePath}");
                continue;
            }

            if (TryGetStructuralSingletonPose(child, out var singletonPose))
            {
                if (!searchActive || singletonPose.MatchesSearch(searchText))
                    DrawPoseLeaf(singletonPose, $"collapsed-{child.RelativePath}");
                continue;
            }

            DrawFolderNode(child, searchFolderCounts);
        }
    }

    private void DrawFolderNode(PoseFolderNode folder, IReadOnlyDictionary<string, int>? searchFolderCounts)
    {
        var searchActive = searchFolderCounts is not null;
        var visibleCount = searchActive
            ? searchFolderCounts!.GetValueOrDefault(folder.RelativePath)
            : folder.TotalPoseCount;
        if (visibleCount == 0)
            return;

        var visibleDirectPoseCount = searchActive
            ? folder.DirectPoses.Count(entry => entry.MatchesSearch(searchText))
            : folder.DirectPoses.Count;
        var visibleChildCount = folder.Children.Count(child =>
            !searchActive || searchFolderCounts!.GetValueOrDefault(child.RelativePath) > 0);
        var hasVisibleContents = visibleDirectPoseCount > 0 || visibleChildCount > 0;

        var flags = ImGuiTreeNodeFlags.SpanAvailWidth |
                    ImGuiTreeNodeFlags.OpenOnArrow |
                    ImGuiTreeNodeFlags.OpenOnDoubleClick;
        if (!searchActive && string.Equals(selectedFolderRelativePath, folder.RelativePath, StringComparison.OrdinalIgnoreCase))
            flags |= ImGuiTreeNodeFlags.Selected;
        if (!hasVisibleContents)
            flags |= ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen;

        if (hasVisibleContents)
        {
            var shouldOpen = searchActive || expandedFolderRelativePaths.Contains(folder.RelativePath);
            ImGui.SetNextItemOpen(shouldOpen, ImGuiCond.Always);
        }

        var displayText = $"{folder.Name} ({visibleCount})";
        var availableBeforeDraw = ImGui.GetContentRegionAvail().X;
        var open = ImGui.TreeNodeEx($"{displayText}##pose-folder-{folder.RelativePath}", flags);
        var toggledOpen = ImGui.IsItemToggledOpen();

        // Folder labels behave like a conventional browser: one click selects, while the arrow
        // or a double-click controls expansion. Clicking the arrow does not replace selection.
        if (!searchActive && ImGui.IsItemClicked(ImGuiMouseButton.Left) && !toggledOpen)
            selectedFolderRelativePath = folder.RelativePath;

        if (!searchActive && hasVisibleContents && toggledOpen)
        {
            if (open)
                expandedFolderRelativePaths.Add(folder.RelativePath);
            else
                expandedFolderRelativePaths.Remove(folder.RelativePath);
        }

        if (ImGui.IsItemHovered() && IsTreeLabelLikelyTruncated(displayText, availableBeforeDraw))
            ImGui.SetTooltip(GetCompactRelativePath(folder.RelativePath));

        if (!open || !hasVisibleContents)
            return;

        DrawFolderContents(folder, searchFolderCounts, $"folder-{folder.RelativePath}");
        ImGui.TreePop();
    }

    private void DrawPoseLeaf(PoseEntry pose, string scope, bool showLocationOnHover = false)
    {
        ImGui.PushID($"{scope}:{pose.RelativePath}");
        try
        {
            var selected = string.Equals(selectedPosePath, pose.FullPath, StringComparison.OrdinalIgnoreCase);
            var favourite = libraryState.IsFavourite(pose);
            var label = favourite ? $"★ {pose.FileName}" : pose.FileName;
            var availableBeforeDraw = ImGui.GetContentRegionAvail().X;

            if (ImGui.Selectable($"{label}##pose", selected))
                SelectPoseForPreview(pose);

            if (ImGui.IsItemHovered() &&
                (showLocationOnHover || ImGui.CalcTextSize(label).X > availableBeforeDraw))
            {
                var folder = GetCompactRelativePath(pose.Folder);
                ImGui.SetTooltip(folder == "." ? pose.FileName : $"{pose.FileName}\n{folder}");
            }

            DrawPoseContextMenu(pose, "leaf");
        }
        finally
        {
            ImGui.PopID();
        }
    }

    private void DrawPoseContextMenu(PoseEntry pose, string scope)
    {
        if (!ImGui.BeginPopupContextItem($"##pose-context-{scope}"))
            return;

        var favourite = libraryState.IsFavourite(pose);
        if (ImGui.MenuItem(favourite ? "Remove from Favourites" : "Add to Favourites"))
            libraryState.ToggleFavourite(pose);

        if (libraryState.IsRecent(pose) && ImGui.MenuItem("Remove from Recently Used"))
            libraryState.RemoveRecent(pose);

        ImGui.Separator();
        if (ImGui.MenuItem("Rename pose..."))
            BeginRenamePose(pose);

        ImGui.EndPopup();
    }

    private static bool TryGetStructuralSingletonPose(PoseFolderNode folder, out PoseEntry pose)
    {
        if (folder.TotalPoseCount == 1)
        {
            pose = folder.Poses[0];
            return true;
        }

        pose = null!;
        return false;
    }

    /// <summary>
    /// The user's common pose-library layout has a generic top-level "Poses" container. Hiding only
    /// that wrapper keeps the filesystem intact while presenting its real pack folders directly under All Poses.
    /// </summary>
    private static bool ShouldFlattenTopLevelContainer(PoseFolderNode folder) =>
        (folder.DirectPoses.Count > 0 || folder.Children.Count > 0) &&
        string.Equals(folder.Name, "Poses", StringComparison.OrdinalIgnoreCase);

    private static bool IsTreeLabelLikelyTruncated(string text, float availableWidth) =>
        ImGui.CalcTextSize(text).X + 28f * ImGuiHelpers.GlobalScale > availableWidth;

    private static string GetCompactRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return ".";

        const string genericRoot = "Poses";
        if (string.Equals(relativePath, genericRoot, StringComparison.OrdinalIgnoreCase))
            return ".";

        var prefix = genericRoot + Path.DirectorySeparatorChar;
        if (relativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return relativePath[prefix.Length..];

        var alternatePrefix = genericRoot + Path.AltDirectorySeparatorChar;
        return relativePath.StartsWith(alternatePrefix, StringComparison.OrdinalIgnoreCase)
            ? relativePath[alternatePrefix.Length..]
            : relativePath;
    }

    private IReadOnlyList<PoseEntry>? GetSearchResults()
    {
        if (string.IsNullOrWhiteSpace(searchText))
            return null;

        return catalog.Poses
            .Where(entry => entry.MatchesSearch(searchText))
            .OrderBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IReadOnlyDictionary<string, int> BuildSearchFolderCounts(IReadOnlyList<PoseEntry> searchResults)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var pose in searchResults)
        {
            var folder = Path.GetDirectoryName(pose.RelativePath);
            while (!string.IsNullOrWhiteSpace(folder))
            {
                counts[folder] = counts.GetValueOrDefault(folder) + 1;
                folder = Path.GetDirectoryName(folder);
            }
        }

        return counts;
    }

    private void SyncLibraryRoot()
    {
        if (!string.Equals(observedLibraryRoot, catalog.RootFolder, StringComparison.OrdinalIgnoreCase))
        {
            observedLibraryRoot = catalog.RootFolder;
            selectedPosePath = null;
            selectedFolderRelativePath = null;
            expandedFolderRelativePaths.Clear();
            return;
        }

        if (selectedPosePath is not null && catalog.FindPoseByFullPath(selectedPosePath) is null)
            selectedPosePath = null;
    }

    private void BeginRenamePose(PoseEntry pose)
    {
        renamePoseRelativePath = pose.RelativePath;
        renamePoseName = pose.FileName;
        renameError = string.Empty;
        renamePopupRequested = true;
    }

    private void DrawRenamePopup()
    {
        const string popupId = "Rename pose##PoseBrowserRename";
        if (renamePopupRequested)
        {
            ImGui.OpenPopup(popupId);
            renamePopupRequested = false;
        }

        if (!ImGui.BeginPopup(popupId))
            return;

        var pose = renamePoseRelativePath is null
            ? null
            : catalog.FindPoseByRelativePath(renamePoseRelativePath);
        if (pose is null)
        {
            ImGui.TextDisabled("This pose is no longer available.");
            if (ImGui.Button("Close"))
                ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextUnformatted("Rename pose");
        ImGui.SetNextItemWidth(280f * ImGuiHelpers.GlobalScale);
        ImGui.InputText("##PoseRenameName", ref renamePoseName, 256);

        if (!string.IsNullOrWhiteSpace(renameError))
            ImGui.TextColored(new Vector4(1f, 0.45f, 0.4f, 1f), renameError);

        if (ImGui.Button("Rename"))
        {
            var oldFullPath = pose.FullPath;
            var oldRelativePath = pose.RelativePath;
            if (catalog.TryRenamePose(pose, renamePoseName, out var renamedPose) && renamedPose is not null)
            {
                libraryState.ReplaceRelativePath(oldRelativePath, renamedPose.RelativePath);
                preview.NotifyPoseRenamed(oldFullPath, renamedPose.FullPath);
                if (string.Equals(selectedPosePath, oldFullPath, StringComparison.OrdinalIgnoreCase))
                    selectedPosePath = renamedPose.FullPath;

                renamePoseRelativePath = renamedPose.RelativePath;
                renameError = string.Empty;
                ImGui.CloseCurrentPopup();
            }
            else
            {
                renameError = catalog.StatusMessage;
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            ImGui.CloseCurrentPopup();

        ImGui.EndPopup();
    }

    private void SelectPoseForPreview(PoseEntry pose)
    {
        selectedPosePath = pose.FullPath;
        preview.RequestPreview(pose.FullPath);
    }

    private void DrawCompanionPreview()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var hostPosition = ImGui.GetWindowPos();
        var hostSize = ImGui.GetWindowSize();
        var mainViewport = ImGui.GetMainViewport();

        // Preserve the compact default, but offer a larger preview for high-resolution
        // displays and users who need more space to inspect a pose.
        var companionWidth = Math.Min((previewExpanded ? 360f : 200f) * scale, mainViewport.Size.X);
        var companionHeight = Math.Min((previewExpanded ? 620f : 360f) * scale, mainViewport.Size.Y);
        var viewportRight = mainViewport.Pos.X + mainViewport.Size.X;
        var rightX = hostPosition.X + hostSize.X;
        var rightSpace = Math.Max(0f, viewportRight - rightX);
        var leftSpace = Math.Max(0f, hostPosition.X - mainViewport.Pos.X);

        // Prefer the right side when it fits. If neither side has enough room, use
        // the wider side and shrink the panel when there is at least compact space.
        if (rightSpace < companionWidth && leftSpace < companionWidth)
        {
            var sideSpace = Math.Max(rightSpace, leftSpace);
            if (sideSpace >= 200f * scale)
                companionWidth = sideSpace;
        }

        var companionX = rightSpace >= companionWidth || (leftSpace < companionWidth && rightSpace >= leftSpace)
            ? rightX
            : hostPosition.X - companionWidth;

        companionX = Math.Clamp(
            companionX,
            mainViewport.Pos.X,
            Math.Max(mainViewport.Pos.X, viewportRight - companionWidth));

        var viewportBottom = mainViewport.Pos.Y + mainViewport.Size.Y;
        var companionY = Math.Clamp(
            hostPosition.Y,
            mainViewport.Pos.Y,
            Math.Max(mainViewport.Pos.Y, viewportBottom - companionHeight));

        ImGui.SetNextWindowPos(new Vector2(companionX, companionY), ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(companionWidth, companionHeight), ImGuiCond.Always);

        var flags = ImGuiWindowFlags.NoTitleBar |
                    ImGuiWindowFlags.NoResize |
                    ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoCollapse |
                    ImGuiWindowFlags.NoSavedSettings |
                    ImGuiWindowFlags.NoScrollbar |
                    ImGuiWindowFlags.NoScrollWithMouse |
                    ImGuiWindowFlags.NoFocusOnAppearing;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(4f * scale, 4f * scale));
        try
        {
            if (ImGui.Begin("##GposeCastPosePreviewCompanion", flags))
            {
                DrawPreviewControls();
                Draw3dPreview();
            }
            ImGui.End();
        }
        finally
        {
            ImGui.PopStyleVar();
        }
    }

    private void DrawPreviewControls()
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var available = ImGui.GetContentRegionAvail().X;
        var toggleLabel = previewExpanded ? "Compact" : "Expand";
        var toggleWidth = ImGui.CalcTextSize(toggleLabel).X + ImGui.GetStyle().FramePadding.X * 2f;
        toggleWidth = Math.Min(toggleWidth, Math.Max(1f, (available - spacing) * 0.5f));

        using (ImRaii.Disabled(!preview.HasSelectedActor || !viewport.IsActive))
        {
            if (ImGui.Button("Reset view", new Vector2(Math.Max(1f, available - toggleWidth - spacing), 0f)))
                viewport.ResetView();
        }

        ImGui.SameLine();
        if (ImGui.Button($"{toggleLabel}##PosePreviewSize", new Vector2(toggleWidth, 0f)))
            previewExpanded = !previewExpanded;

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(previewExpanded ? "Return to the compact preview" : "Enlarge the 3D pose preview");
    }

    private void Draw3dPreview()
    {
        if (!preview.HasSelectedActor)
        {
            ImGui.TextDisabled("Select a picked actor.");
            return;
        }

        if (!viewport.TryGetTexture(out var textureId, out var textureWidth, out var textureHeight))
        {
            var color = viewport.StatusIsError
                ? new Vector4(1f, 0.45f, 0.4f, 1f)
                : new Vector4(0.55f, 0.8f, 1f, 1f);
            ImGui.TextColored(color, viewport.StatusMessage);
            return;
        }

        var region = ImGui.GetContentRegionAvail();
        var aspect = textureWidth > 0 && textureHeight > 0
            ? textureWidth / (float)textureHeight
            : 0.6f;
        if (!float.IsFinite(aspect) || aspect <= 0.1f || aspect > 3f)
            aspect = 0.6f;

        // Fit the existing render texture into the available panel space without
        // cropping or stretching, regardless of the selected preview size.
        if (region.X <= 1f || region.Y <= 1f)
            return;

        var imageWidth = Math.Min(region.X, region.Y * aspect);
        var imageHeight = imageWidth / aspect;

        if (imageWidth < region.X)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (region.X - imageWidth) * 0.5f);

        ImGui.Image(textureId, new Vector2(imageWidth, imageHeight));

        var previewHovered = ImGui.IsItemHovered();
        var io = ImGui.GetIO();

        if (previewHovered)
        {
            ImGui.SetTooltip("Middle-drag: rotate\nRight-drag: move\nMouse wheel: zoom");

            if (ImGui.IsMouseDragging(ImGuiMouseButton.Middle))
                viewport.RotateCamera(io.MouseDelta.X * 2f, io.MouseDelta.Y * 2f);

            if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                previewRightDragActive = true;

            if (Math.Abs(io.MouseWheel) > 0.001f)
                viewport.ZoomCamera(-io.MouseWheel * 0.35f);
        }

        if (previewRightDragActive)
        {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Right))
                viewport.MovePreview(io.MouseDelta.X, io.MouseDelta.Y);
            else
                previewRightDragActive = false;
        }

    }

    private void OpenFolderPicker()
    {
        var startPath = string.IsNullOrWhiteSpace(catalog.RootFolder) ? null : catalog.RootFolder;
        fileDialogs.OpenFolderDialog(
            "Choose pose folder",
            (success, path) =>
            {
                if (success && !string.IsNullOrWhiteSpace(path))
                    catalog.SetRootFolder(path);
            },
            startPath,
            isModal: false);
    }
}
