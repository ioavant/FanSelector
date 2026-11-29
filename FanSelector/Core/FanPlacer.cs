using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace FanSelector.Core
{
    internal class PlacementResult
    {
        public bool Placed { get; set; }
        public bool Cancelled { get; set; }

        /// <summary>Something to tell the user. Null when there is nothing to say.</summary>
        public string Message { get; set; }

        public static PlacementResult Cancel() { return new PlacementResult { Cancelled = true }; }
        public static PlacementResult Fail(string message) { return new PlacementResult { Message = message }; }
    }

    internal static class FanPlacer
    {
        /// <summary>
        /// Ask for a point and put the chosen fan type there, loading that one type
        /// from the family file first when the project does not have it yet.
        ///
        /// The point is picked BEFORE the transaction opens. Picking is a modal
        /// user interaction and has no business running inside an open
        /// transaction — and pressing Esc during the pick is a cancellation, not
        /// an error.
        /// </summary>
        /// <param name="requestedAirFlow">
        /// What the user searched for, in internal units. Not the catalogue's own
        /// figure: it is the duty the system has to carry, and it is what a
        /// generated stub's terminal is given.
        /// </param>
        /// <param name="addStub">
        /// Decided at insertion time in the Fan Selector window, which seeds it
        /// from the family's own setting. Whether THIS fan gets a stub is a
        /// property of the placement, not of the family.
        /// </param>
        /// <param name="silencerIn">
        /// Inlet attenuator length in duct diameters; 0 for none, null when this
        /// family has no attenuators at all.
        /// </param>
        /// <param name="silencerOut">Outlet attenuator length, as above.</param>
        public static PlacementResult Place(UIDocument uidoc, FanCandidate candidate,
                                            FamilyMapping mapping, FanSettings settings,
                                            double requestedAirFlow, bool addStub,
                                            int? silencerIn, int? silencerOut)
        {
            if (uidoc == null || candidate == null) return PlacementResult.Fail("Nothing to place.");

            Document doc = uidoc.Document;

            XYZ point;
            try
            {
                point = uidoc.Selection.PickPoint("Click the insertion point for " + candidate.Designation);
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return PlacementResult.Cancel();
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                // Raised in views that cannot host a point pick: a schedule, and
                // equally a 3D view, which has no work plane to pick on.
                return PlacementResult.Fail(
                    "This view does not accept a point. Switch to a plan or a section view and try again.");
            }

            Level level = ResolveLevel(uidoc, point);
            if (level == null)
                return PlacementResult.Fail("The project has no levels, so there is nothing to host the fan on.");

            using (Transaction transaction = new Transaction(doc, "Place fan"))
            {
                transaction.Start();
                try
                {
                    string problem;
                    string typeNote;
                    FamilySymbol symbol = Resolve(doc, candidate, mapping, out typeNote, out problem);
                    if (symbol == null)
                    {
                        transaction.RollBack();
                        return PlacementResult.Fail(problem);
                    }

                    if (!symbol.IsActive)
                    {
                        symbol.Activate();
                        doc.Regenerate();
                    }

                    XYZ target = new XYZ(point.X, point.Y, point.Z + settings.MountingOffsetFt);
                    FamilyInstance instance = doc.Create.NewFamilyInstance(
                        target, symbol, level, StructuralType.NonStructural);

                    // Regenerate before asking where it went. Straight out of
                    // NewFamilyInstance the instance still reports the point it was
                    // asked for; the family's own placement only shows once it has
                    // been built, and a reading taken before that moves a fan that
                    // was never off.
                    doc.Regenerate();

                    // Where it actually landed is measured, not assumed. How
                    // NewFamilyInstance treats the point depends on how the
                    // family was authored - a work-plane-based family, or one
                    // with its own elevation parameter, can come out well above
                    // the point that was clicked, which is no use to anyone.
                    string placeNote = PinTo(doc, instance, target, "placing it", null);

                    string writeNote = WriteFigures(instance, mapping, candidate, "The fan was placed.");

                    // Before the stub: attenuators lengthen the fan, and a stub
                    // grown first would be left hanging where the connector used
                    // to be. Regenerate so the connectors are where they now are.
                    string silencerNote = Silencers.Apply(instance, silencerIn, silencerOut);
                    doc.Regenerate();

                    // Pinned again HERE, while the fan is still on its own. This is
                    // the regeneration at which a family that applies its own
                    // placement does it, and it is the last moment the fan can be
                    // moved by itself: everything after this hangs something off it.
                    placeNote = Join(placeNote, PinTo(doc, instance, target, "its figures were written", null));

                    List<ElementId> stubParts = null;
                    string stubNote = null;
                    if (addStub)
                        stubNote = DuctStub.Build(doc, instance, mapping, settings, requestedAirFlow,
                                                  out stubParts);

                    // And once more at the end, after a regeneration — but now the
                    // stub goes WITH the fan. Revit does not carry a connected duct
                    // along when one end of it moves: it STRETCHES the duct and
                    // leaves the far end where it was. A fan corrected on its own
                    // after the stub was grown therefore walks away from its own
                    // closer, which stays behind at the old position with a duct of
                    // that whole distance between them.
                    doc.Regenerate();
                    placeNote = Join(placeNote, PinTo(doc, instance, target,
                                                      addStub ? "growing the stub" : "regenerating",
                                                      stubParts));

                    transaction.Commit();
                    return new PlacementResult
                    {
                        Placed = true,
                        Message = Join(Join(Join(Join(typeNote, writeNote), silencerNote), stubNote), placeNote)
                    };
                }
                catch (Exception exception)
                {
                    transaction.RollBack();
                    return PlacementResult.Fail("The fan could not be placed: " + exception.Message);
                }
            }
        }

        /// <summary>
        /// Give fans already in the model the chosen type and figures, instead of
        /// placing a new one. Takes the fans selected in Revit; with none of this
        /// family selected, asks for them to be picked.
        ///
        /// Only fans of the mapped family are touched. Swapping a fan into a
        /// different family is a modelling decision, not a selection one, and its
        /// connectors may not line up with the ducts already on it.
        ///
        /// No stub here: these fans are normally connected already.
        /// </summary>
        public static PlacementResult ApplyToSelection(UIDocument uidoc, FanCandidate candidate,
                                                       FamilyMapping mapping,
                                                       int? silencerIn, int? silencerOut)
        {
            if (uidoc == null || candidate == null || mapping == null)
                return PlacementResult.Fail("Nothing to apply.");

            Document doc = uidoc.Document;
            var filter = new FamilyFilter(mapping.FamilyName);

            ICollection<ElementId> selected = uidoc.Selection.GetElementIds();
            List<FamilyInstance> fans = selected
                .Select(id => doc.GetElement(id))
                .Where(filter.AllowElement)
                .Cast<FamilyInstance>()
                .ToList();
            int ignored = selected.Count - fans.Count;

            if (fans.Count == 0)
            {
                ignored = 0;
                try
                {
                    fans = uidoc.Selection.PickObjects(ObjectType.Element, filter,
                            "Pick the \"" + mapping.FamilyName + "\" fans to set to " + candidate.Designation
                            + ", then click Finish")
                        .Select(r => doc.GetElement(r))
                        .Cast<FamilyInstance>()
                        .ToList();
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    return PlacementResult.Cancel();
                }
                if (fans.Count == 0) return PlacementResult.Cancel();
            }

            using (Transaction transaction = new Transaction(doc, "Set fan type"))
            {
                transaction.Start();
                try
                {
                    string problem;
                    string typeNote;
                    FamilySymbol symbol = Resolve(doc, candidate, mapping, out typeNote, out problem);
                    if (symbol == null)
                    {
                        transaction.RollBack();
                        return PlacementResult.Fail(problem);
                    }

                    if (!symbol.IsActive)
                    {
                        symbol.Activate();
                        doc.Regenerate();
                    }

                    // Where each fan stands now. A type change is not supposed to
                    // move anything, but the same families that fight their
                    // placement can shift when their size changes.
                    var anchors = new Dictionary<ElementId, XYZ>();
                    foreach (FamilyInstance fan in fans)
                    {
                        LocationPoint location = fan.Location as LocationPoint;
                        if (location != null && location.Point != null) anchors[fan.Id] = location.Point;
                    }

                    // Notes are usually the same for every fan; each is said once.
                    var notes = new List<string>();
                    foreach (FamilyInstance fan in fans)
                    {
                        if (fan.Symbol == null || fan.Symbol.Id != symbol.Id) fan.ChangeTypeId(symbol.Id);
                        notes.Add(WriteFigures(fan, mapping, candidate, "The type was set."));
                        notes.Add(Silencers.Apply(fan, silencerIn, silencerOut));
                    }

                    doc.Regenerate();
                    foreach (FamilyInstance fan in fans)
                    {
                        XYZ anchor;
                        if (anchors.TryGetValue(fan.Id, out anchor))
                            notes.Add(PinTo(doc, fan, anchor, "changing its type", null));
                    }

                    transaction.Commit();

                    // A plain confirmation first: unlike a placement, the change
                    // may not be visible at all in the current view.
                    string message = fans.Count + (fans.Count == 1 ? " fan" : " fans") + " set to "
                                   + candidate.Designation + " (type \"" + symbol.Name + "\").";
                    message = Join(message, typeNote);
                    foreach (string note in notes.Where(n => !string.IsNullOrEmpty(n)).Distinct())
                        message = Join(message, note);
                    if (ignored > 0)
                        message = Join(message, ignored + " other selected element" + (ignored == 1 ? "" : "s")
                                                + " not of \"" + mapping.FamilyName + "\" "
                                                + (ignored == 1 ? "was" : "were") + " left untouched.");

                    return new PlacementResult { Placed = true, Message = message };
                }
                catch (Exception exception)
                {
                    transaction.RollBack();
                    return PlacementResult.Fail("The selected fans could not be changed: " + exception.Message);
                }
            }
        }

        /// <summary>Lets through placed instances of one family, and nothing else.</summary>
        private class FamilyFilter : ISelectionFilter
        {
            private readonly string _familyName;

            public FamilyFilter(string familyName) { _familyName = familyName; }

            public bool AllowElement(Element element)
            {
                var instance = element as FamilyInstance;
                return instance != null && instance.Symbol != null && instance.Symbol.Family != null
                    && string.Equals(instance.Symbol.Family.Name, _familyName, StringComparison.OrdinalIgnoreCase);
            }

            public bool AllowReference(Reference reference, XYZ position) { return false; }
        }

        /// <summary>
        /// Move the fan to the point the user clicked, if it is not already
        /// there. Returns a note when the correction was big enough to be worth
        /// mentioning, so a family that fights its placement is visible rather
        /// than quietly compensated for every time.
        /// </summary>
        /// <param name="after">What had just happened, for that note.</param>
        /// <param name="carry">
        /// Elements that must move with it, or null. Anything JOINED to the fan
        /// belongs here: Revit treats a move of one end of a connected duct as a
        /// stretch, so moving the fan alone pulls the duct out instead of taking
        /// it along, and whatever hangs off its far end never moves at all.
        /// </param>
        private static string PinTo(Document doc, FamilyInstance instance, XYZ target, string after,
                                    ICollection<ElementId> carry)
        {
            // Feet. Below this nothing is wrong: it is the rounding of a
            // transform, not a displacement.
            const double Negligible = 1e-4;          // ≈ 0.03 mm
            const double WorthSaying = 1.0 / 25.4;   // 1 mm

            LocationPoint location = instance == null ? null : instance.Location as LocationPoint;
            if (location == null || location.Point == null) return null;

            XYZ delta = target - location.Point;
            double distance = delta.GetLength();
            if (distance < Negligible) return null;

            try
            {
                var moving = new List<ElementId>();
                moving.Add(instance.Id);
                if (carry != null)
                    foreach (ElementId id in carry)
                        if (id != null && id != ElementId.InvalidElementId
                            && !moving.Contains(id) && doc.GetElement(id) != null)
                            moving.Add(id);

                // One transform over the whole set: every joint inside it is kept,
                // because nothing inside it moves relative to anything else.
                ElementTransformUtils.MoveElements(doc, moving, delta);
            }
            catch (Exception exception)
            {
                return "The fan was placed " + Length(doc, distance) + " from the point that was clicked, "
                     + "and could not be moved back: " + exception.Message;
            }

            if (distance < WorthSaying) return null;

            return "Revit put the fan " + Length(doc, distance) + " away from the point that was clicked "
                 + "when " + after + "; it was moved back onto the point.";
        }

        /// <summary>A length in the project's own units, for a message.</summary>
        private static string Length(Document doc, double feet)
        {
            try { return RevitUnits.Format(doc.GetUnits(), SpecTypeId.Length, feet); }
            catch { return feet.ToString("0.###") + " ft"; }
        }

        /// <summary>
        /// The type to place. If the project already has it — which it normally
        /// does, because a family holds one type per physical size and a project
        /// tends to have the sizes it uses — that one is used untouched. Only when
        /// it is missing is the family file loaded, and then without overwriting
        /// anything already there.
        ///
        /// Note this looks for the TYPE name, not the catalogue designation: the
        /// line "710/9/30/5Z" asks for the family's "710", and no amount of
        /// loading will produce a type called "710/9/30/5Z".
        /// </summary>
        private static FamilySymbol Resolve(Document doc, FanCandidate candidate,
                                            FamilyMapping mapping, out string note, out string problem)
        {
            note = null;
            problem = null;
            if (candidate.Symbol != null) return candidate.Symbol;

            CatalogFile file = CatalogFile.For(mapping.CatalogPath);
            string typeColumn = FanSearch.EffectiveTypeColumn(doc, mapping, file);
            List<string> wanted = FanSearch.TypeNameCandidates(typeColumn, candidate.Row, file);
            if (wanted.Count == 0) wanted.Add(candidate.TypeName);

            // Between searching and inserting, somebody may have loaded it.
            FamilySymbol already = FindAny(doc, mapping.FamilyName, wanted);
            if (already != null) return Accept(already, candidate, ref note);

            string familyFile = FamilyFileFor(mapping);
            if (familyFile == null)
            {
                problem = "The type \"" + candidate.TypeName + "\" is not in this project, and the family "
                        + "file it should come from was not found beside the catalogue.\n\n"
                        + "Put the .rfa next to:\n" + mapping.CatalogPath;
                return null;
            }

            try
            {
                Family family;
                doc.LoadFamily(familyFile, new LoadOptions(), out family);
            }
            catch (Exception exception)
            {
                problem = "The family could not be loaded from:\n" + familyFile + "\n\n" + exception.Message;
                return null;
            }

            doc.Regenerate();

            // LoadFamily reports false when the family was already present, which
            // says nothing about whether the wanted type arrived — so look rather
            // than trust the return value.
            FamilySymbol loaded = FindAny(doc, mapping.FamilyName, wanted);
            if (loaded == null)
            {
                problem = "The catalogue line \"" + candidate.Designation + "\" could not be matched to any "
                        + "type of \"" + mapping.FamilyName + "\".\n\nLooked for: "
                        + string.Join(", ", wanted.ToArray())
                        + "\n\n" + Existing(doc, mapping.FamilyName)
                        + "\n\nSet \"Revit type name from\" in Options to the catalogue column holding "
                        + "those names.";
                return null;
            }

            note = "The type \"" + loaded.Name + "\" was not in the model, so the family was loaded from "
                 + "its file. Types already in the project were left as they were.";
            return Accept(loaded, candidate, ref note);
        }

        /// <summary>
        /// Take the type that was actually found, and say so when it is not the
        /// one the mapping asked for — that means the type column is pointing
        /// somewhere else, and the user should know rather than wonder.
        /// </summary>
        private static FamilySymbol Accept(FamilySymbol symbol, FanCandidate candidate, ref string note)
        {
            if (!string.Equals(symbol.Name, candidate.TypeName, StringComparison.OrdinalIgnoreCase))
                note = Join(note,
                    "The mapping expected the family type \"" + candidate.TypeName + "\" for line \""
                    + candidate.Designation + "\", but the family has \"" + symbol.Name + "\", which was "
                    + "used instead. Set \"Revit type name from\" in Options to the column holding \""
                    + symbol.Name + "\" so this is not a guess every time.");

            candidate.TypeName = symbol.Name;
            return symbol;
        }

        /// <summary>
        /// What the family DOES have. Without this a failure says only what was
        /// missing, which leaves the user — and anyone they ask — guessing at the
        /// naming the family actually uses.
        /// </summary>
        private static string Existing(Document doc, string familyName)
        {
            List<string> names = ParameterScanner.SymbolsOf(doc, familyName)
                .Select(s => s.Name).ToList();

            if (names.Count == 0)
                return "The family has no types in this project at all.";

            const int show = 20;
            string listed = string.Join(", ", names.Take(show).ToArray());
            if (names.Count > show) listed += ", … (" + (names.Count - show) + " more)";
            return "The " + names.Count + " types it does have are named: " + listed;
        }

        private static FamilySymbol FindAny(Document doc, string familyName, List<string> typeNames)
        {
            List<FamilySymbol> symbols = ParameterScanner.SymbolsOf(doc, familyName);
            foreach (string wanted in typeNames)
            {
                FamilySymbol hit = symbols.FirstOrDefault(
                    s => string.Equals(s.Name, wanted, StringComparison.OrdinalIgnoreCase));
                if (hit != null) return hit;
            }
            return null;
        }

        /// <summary>The .rfa beside the catalogue, under the same name, or null.</summary>
        private static string FamilyFileFor(FamilyMapping mapping)
        {
            if (mapping == null || string.IsNullOrEmpty(mapping.CatalogPath)) return null;
            try
            {
                string candidate = Path.ChangeExtension(mapping.CatalogPath, ".rfa");
                return File.Exists(candidate) ? candidate : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Loading must never rewrite a type the project already has. The office
        /// copy of a family is the authority on its own types — this add-in is
        /// only here to bring in one that is missing.
        /// </summary>
        private class LoadOptions : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
            {
                overwriteParameterValues = false;
                return true;
            }

            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse,
                                            out FamilySource source, out bool overwriteParameterValues)
            {
                source = FamilySource.Project;
                overwriteParameterValues = false;
                return true;
            }
        }

        private static string Join(string first, string second)
        {
            if (string.IsNullOrEmpty(first)) return second;
            if (string.IsNullOrEmpty(second)) return first;
            return first + "\n\n" + second;
        }

        /// <summary>
        /// Copy the catalogue figures onto the placed fan, into whichever family
        /// parameters the user mapped. This is what the whole write half of the
        /// mapping is for: a fan family normally declares air flow and pressure as
        /// instance parameters that hold nothing until something fills them.
        ///
        /// Both sides are in internal units, so nothing is converted here.
        /// </summary>
        private static string WriteFigures(FamilyInstance instance, FamilyMapping mapping,
                                           FanCandidate candidate, string lead)
        {
            if (instance == null || mapping == null) return null;

            var problems = new List<string>();

            foreach (QuantityInfo info in Quantities.All)
            {
                string parameterName = mapping.Param(info.Quantity);
                if (string.IsNullOrEmpty(parameterName)) continue;

                double value;
                if (!candidate.Values.TryGetValue(info.Quantity, out value)) continue;

                Parameter parameter;
                try { parameter = instance.LookupParameter(parameterName); }
                catch { parameter = null; }

                // A mapped target that cannot be written is not a reason to drop
                // the value on the floor. A fan family usually has a writable
                // twin of the same kind — "Override AirFlow" beside a calculated
                // "TES_AirFlow" — so use it and say so, rather than refusing and
                // leaving the user to work out which name was meant.
                if (parameter == null || parameter.IsReadOnly)
                {
                    Parameter substitute = Writable(instance, info);
                    if (substitute == null)
                    {
                        problems.Add("\"" + parameterName + "\" (" + info.DisplayName + ") "
                                     + (parameter == null
                                            ? "is not a parameter of this fan"
                                            : "is read-only")
                                     + ", and the fan has no writable one of that kind");
                        continue;
                    }

                    problems.Add("\"" + parameterName + "\" (" + info.DisplayName + ") "
                                 + (parameter == null ? "does not exist" : "is read-only")
                                 + " — \"" + substitute.Definition.Name + "\" was written instead. "
                                 + "Set it as the target in Options to make that permanent.");
                    parameter = substitute;
                }

                try
                {
                    if (parameter.StorageType == StorageType.Double) parameter.Set(value);
                    else if (parameter.StorageType == StorageType.Integer)
                        parameter.Set((int)Math.Round(value));
                    else if (parameter.StorageType == StorageType.String)
                        parameter.Set(value.ToString("0.###", System.Globalization.CultureInfo.CurrentCulture));
                    else problems.Add("\"" + parameterName + "\" cannot hold a number");
                }
                catch (Exception exception)
                {
                    problems.Add("\"" + parameterName + "\": " + exception.Message);
                }
            }

            if (problems.Count == 0) return null;

            return lead + " About the figures written onto it:\n\n  • "
                 + string.Join("\n  • ", problems.ToArray())
                 + "\n\nThe \"write to\" column in Options for this family is where these are set.";
        }

        /// <summary>
        /// A parameter of this fan that can actually take this figure: writable,
        /// of a fitting kind, and named like the thing it holds.
        /// </summary>
        private static Parameter Writable(FamilyInstance instance, QuantityInfo info)
        {
            var candidates = new List<Parameter>();
            try
            {
                foreach (Parameter parameter in instance.Parameters)
                {
                    if (parameter == null || parameter.Definition == null) continue;
                    if (parameter.IsReadOnly) continue;
                    if (!Quantities.AcceptsSpec(info, RevitUnits.SpecOf(parameter))) continue;
                    candidates.Add(parameter);
                }
            }
            catch { return null; }

            foreach (string hint in info.NameHints)
                foreach (Parameter parameter in candidates)
                    if (parameter.Definition.Name.IndexOf(hint, StringComparison.CurrentCultureIgnoreCase) >= 0)
                        return parameter;

            return candidates.Count == 1 ? candidates[0] : null;
        }

        /// <summary>
        /// The level to host the instance on: the view's own level in a plan, and
        /// otherwise the nearest level at or below the picked point. Reading
        /// ActiveView.GenLevel unguarded throws in every 3D view and section.
        ///
        /// The view is taken from the UIDocument, not the Document: the point was
        /// picked in the view the user is looking at, and that is the one that has
        /// to decide the level. Document.ActiveView answers for the document,
        /// which is not the same thing once a second window is open on it.
        /// </summary>
        private static Level ResolveLevel(UIDocument uidoc, XYZ point)
        {
            Document doc = uidoc.Document;

            try
            {
                View active = uidoc.ActiveView;
                Level viewLevel = active == null ? null : active.GenLevel;
                if (viewLevel != null) return viewLevel;
            }
            catch { /* some view types throw rather than return null */ }

            List<Level> levels;
            try
            {
                levels = new FilteredElementCollector(doc)
                    .OfClass(typeof(Level))
                    .Cast<Level>()
                    .OrderBy(l => l.Elevation)
                    .ToList();
            }
            catch { return null; }

            if (levels.Count == 0) return null;

            Level below = levels.LastOrDefault(l => l.Elevation <= point.Z + 1e-6);
            return below ?? levels[0];
        }
    }
}
