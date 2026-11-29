using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Autodesk.Revit.DB;
using FanSelector.Core;
// Autodesk.Revit.DB has its own Binding (a parameter binding) and Grid (a modelled
// grid line), so those names are ambiguous once the Revit namespace is in scope.
// In this file they always mean the WPF ones.
using Binding = System.Windows.Data.Binding;
using Grid = System.Windows.Controls.Grid;

namespace FanSelector.UI
{
    /// <summary>
    /// The selection window: pick a configured family, state the duty, and get
    /// back the types of that family that can deliver it.
    /// </summary>
    internal partial class MainWindow : Window
    {
        private readonly Document _doc;
        private readonly Units _units;

        private FanSettings _settings;
        private ForgeTypeId _airFlowSpec;
        private ForgeTypeId _pressureSpec;

        /// <summary>
        /// The picture of the selected family. One of the four shipped inside the
        /// add-in, chosen from the family's name, and changing when the fan does —
        /// exactly as the old version behaved.
        /// </summary>
        private System.Windows.Media.ImageSource _familyImage;

        /// <summary>Whether the fan about to be placed should get a duct stub.</summary>
        public bool StubRequested { get { return StubBox.IsChecked == true; } }

        /// <summary>
        /// Inlet attenuator length in duct diameters, or null when this family has
        /// no attenuators to set. Null and zero are different answers: zero is a
        /// fan explicitly without one, and has to be written.
        /// </summary>
        public int? SilencerIn { get { return Chosen(SilencerInBox); } }

        /// <summary>Outlet attenuator length in duct diameters, or null as above.</summary>
        public int? SilencerOut { get { return Chosen(SilencerOutBox); } }

        private int? Chosen(ComboBox box)
        {
            if (SilencerPanel.Visibility != System.Windows.Visibility.Visible) return null;
            return box.SelectedIndex < 0 ? 0 : box.SelectedIndex;   // the items are 0, 1, 2 in order
        }

        /// <summary>
        /// The air flow the last search asked for, in internal units. Handed to
        /// placement, where a generated duct stub's terminal is given the DUTY
        /// rather than the catalogue's own rating.
        /// </summary>
        public double RequestedAirFlow { get; private set; }

        /// <summary>The type the user chose to place. Non-null only when the dialog returned true.</summary>
        public FanCandidate SelectedCandidate { get; private set; }

        /// <summary>The mapping the chosen type belongs to, needed to write the instance air flow.</summary>
        public FamilyMapping SelectedMapping { get; private set; }

        /// <summary>
        /// True when the choice is to be applied to fans already in the model
        /// ("Set selected") rather than placed as a new one ("Insert fan").
        /// </summary>
        public bool ApplyToSelection { get; private set; }

        /// <summary>Settings as they stand after any trip through the Options dialog.</summary>
        public FanSettings CurrentSettings { get { return _settings; } }

        public MainWindow(Document doc, FanSettings settings)
        {
            Branding.BrandIcon.Apply(this);
            InitializeComponent();

            _doc = doc;
            _units = doc.GetUnits();
            _settings = settings;

            Title = Brand.FullProductName;
            TitleText.Text = Brand.ProductDisplayName + "  —  v" + UpdateChecker.CurrentVersion;
            LogoImage.Source = WindowSupport.Image("logo.png");
            if (LogoImage.Source == null) LogoImage.Visibility = System.Windows.Visibility.Collapsed;

            string banner = WindowSupport.UpdateBannerText();
            if (banner != null)
            {
                BannerText.Text = banner;
                BannerBorder.Visibility = System.Windows.Visibility.Visible;
            }

            ToleranceBox.Text = _settings.TolerancePercent.ToString("0.#", CultureInfo.CurrentCulture);
            FillSystemTypes();
            LoadFamilies(null);
        }

        // ── Chromeless window ─────────────────────────────────────────────────

        // Moving is left to Windows: the header lies in the WindowChrome caption
        // (see the XAML). What a real caption also does is maximise on a double
        // click, which for a dialog with no restore button only strands it, so
        // that one message is swallowed.

        private const int WM_NCLBUTTONDBLCLK = 0x00A3;
        private const int HTCAPTION = 2;

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var source = System.Windows.Interop.HwndSource.FromHwnd(
                new System.Windows.Interop.WindowInteropHelper(this).Handle);
            if (source != null) source.AddHook(SwallowCaptionDoubleClick);
        }

        private static IntPtr SwallowCaptionDoubleClick(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam,
                                                        ref bool handled)
        {
            if (msg == WM_NCLBUTTONDBLCLK && wParam.ToInt64() == HTCAPTION) handled = true;
            return IntPtr.Zero;
        }

        private void OnClose(object sender, RoutedEventArgs e)
        {
            Close();
        }

        // ── Attenuators ───────────────────────────────────────────────────────

        /// <summary>
        /// The attenuator fields belong to families that can actually build them,
        /// and to no others. Asked of the family rather than decided from its
        /// name, so this stays true of any family authored the same way.
        ///
        /// Reading a family definition is not instant; it is cached for the
        /// session, so this costs once per family.
        /// </summary>
        private void ShowSilencers(FamilyMapping mapping)
        {
            bool available = false;
            if (mapping != null)
            {
                System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
                try { available = Silencers.Available(_doc, mapping.FamilyName); }
                finally { System.Windows.Input.Mouse.OverrideCursor = null; }
            }

            SilencerPanel.Visibility = available
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;
        }

        // ── Duct system for a generated stub ──────────────────────────────────

        /// <summary>"(automatic)" is a real answer: the stub then joins the system
        /// the fan's own connector already belongs to.</summary>
        private const string Automatic = "(automatic)";

        private void FillSystemTypes()
        {
            var items = new List<string> { Automatic };
            items.AddRange(ParameterScanner.DuctSystemTypes(_doc));

            string stored = _settings.DuctSystemType;
            if (!string.IsNullOrEmpty(stored) &&
                !items.Contains(stored, StringComparer.OrdinalIgnoreCase)) items.Add(stored);

            SystemTypeBox.ItemsSource = items;
            SystemTypeBox.SelectedItem = string.IsNullOrEmpty(stored)
                ? Automatic
                : items.FirstOrDefault(n => string.Equals(n, stored, StringComparison.OrdinalIgnoreCase))
                  ?? Automatic;
        }

        private void OnSystemTypeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_settings == null) return;
            string chosen = SystemTypeBox.SelectedItem as string;
            _settings.DuctSystemType = string.IsNullOrEmpty(chosen) || chosen == Automatic ? null : chosen;

            // Saved as it changes: it is a standing preference, not something to
            // re-pick every time the window opens.
            _settings.Save();
        }

        // ── Family selection ──────────────────────────────────────────────────

        private void LoadFamilies(string selectName)
        {
            FamilyCombo.ItemsSource = null;
            FamilyCombo.ItemsSource = _settings.Families;

            if (_settings.Families.Count == 0)
            {
                StatusText.Text = "No fan family has been set up yet — open Options and map one.";
                return;
            }

            FamilyMapping select = selectName == null ? null : _settings.Find(selectName);
            FamilyCombo.SelectedItem = select ?? _settings.Families[0];
        }

        private FamilyMapping Mapping { get { return FamilyCombo.SelectedItem as FamilyMapping; } }

        private void OnFamilyChanged(object sender, SelectionChangedEventArgs e)
        {
            FamilyMapping mapping = Mapping;
            ResultsGrid.ItemsSource = null;
            InsertButton.IsEnabled = false;
            SetSelectedButton.IsEnabled = false;

            _familyImage = mapping == null ? null : WindowSupport.Image(FanImages.For(mapping.FamilyName));
            PreviewImage.Source = _familyImage;
            StubBox.IsChecked = mapping != null && mapping.AddDuctStub;
            ShowSilencers(mapping);

            if (mapping == null)
            {
                _airFlowSpec = null;
                _pressureSpec = null;
                AirFlowUnit.Text = string.Empty;
                PressureUnit.Text = string.Empty;
                return;
            }

            // The search boxes are read in the units the catalogue column itself
            // declares, so a catalogue in CFM and inWG works as well as one in
            // m³/h and Pa.
            _airFlowSpec = FanSearch.SpecFor(mapping, FanQuantity.AirFlow);
            _pressureSpec = FanSearch.SpecFor(mapping, FanQuantity.Pressure);
            AirFlowUnit.Text = RevitUnits.Symbol(_units, _airFlowSpec);
            PressureUnit.Text = RevitUnits.Symbol(_units, _pressureSpec);

            BuildColumns(mapping);
            StatusText.Text = string.Empty;
        }

        /// <summary>
        /// Columns follow the mapping: a quantity nobody mapped is not an empty
        /// column, it is no column.
        /// </summary>
        private void BuildColumns(FamilyMapping mapping)
        {
            ResultsGrid.Columns.Clear();
            AddColumn("Designation", "Designation", 2.2);

            // Only worth a column when it differs from the designation, which is
            // exactly when a type column has been mapped.
            if (!string.IsNullOrEmpty(mapping.TypeColumn)) AddColumn("Revit type", "TypeName", 1);

            AddColumn(Quantities.AirFlow.ColumnHeader, "AirFlowText", 1);
            AddColumn(Quantities.Pressure.ColumnHeader, "PressureText", 1);

            if (!string.IsNullOrEmpty(mapping.PowerColumn))
                AddColumn(Quantities.Power.ColumnHeader, "PowerText", 1);
            if (!string.IsNullOrEmpty(mapping.SpeedColumn))
                AddColumn(Quantities.Speed.ColumnHeader, "SpeedText", 1);
            if (!string.IsNullOrEmpty(mapping.SfpColumn))
                AddColumn(Quantities.Sfp.ColumnHeader, "SfpText", 1);
            if (!string.IsNullOrEmpty(mapping.SoundPowerColumn))
                AddColumn(Quantities.SoundPower.ColumnHeader, "SoundText", 1);

            for (int i = 0; i < mapping.ExtraColumns.Count; i++)
                AddColumn(mapping.ExtraColumns[i], "Extras[" + i + "]", 1);

            AddColumn("Off by", "DeviationText", 0.7);
            // A catalogue holds every type the manufacturer offers, so most rows
            // are normally not in the model yet. Saying so up front beats a
            // surprise at insert time.
            AddColumn("In model", "LoadedText", 0.8);
        }

        private void AddColumn(string header, string path, double starWidth)
        {
            ResultsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = header,
                Binding = new Binding(path),
                Width = new DataGridLength(starWidth, DataGridLengthUnitType.Star)
            });
        }

        // ── Search ────────────────────────────────────────────────────────────

        private void OnSortChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ResultsGrid != null && ResultsGrid.ItemsSource != null) RunSearch();
        }

        private void OnSearch(object sender, RoutedEventArgs e)
        {
            RunSearch();
        }

        private void RunSearch()
        {
            FamilyMapping mapping = Mapping;
            if (mapping == null)
            {
                Warn("Choose a fan family first. If the list is empty, set one up in Options.");
                return;
            }

            double airFlow;
            if (!RevitUnits.TryParse(_units, _airFlowSpec, AirFlowBox.Text, out airFlow) || airFlow <= 0.0)
            {
                Warn("Enter the air flow you need, in " +
                     Describe(_airFlowSpec) + ". It has to be greater than zero.");
                AirFlowBox.Focus();
                AirFlowBox.SelectAll();
                return;
            }

            double pressure;
            if (!RevitUnits.TryParse(_units, _pressureSpec, PressureBox.Text, out pressure) || pressure <= 0.0)
            {
                Warn("Enter the pressure you need, in " +
                     Describe(_pressureSpec) + ". It has to be greater than zero.");
                PressureBox.Focus();
                PressureBox.SelectAll();
                return;
            }

            double tolerance;
            if (!double.TryParse(ToleranceBox.Text, NumberStyles.Any, CultureInfo.CurrentCulture, out tolerance)
                || tolerance <= 0.0 || tolerance > 100.0)
            {
                Warn("The tolerance has to be a percentage between 0 and 100, for example 10.");
                ToleranceBox.Focus();
                ToleranceBox.SelectAll();
                return;
            }

            SearchResult result = FanSearch.Run(_doc, mapping, airFlow, pressure, tolerance, SelectedSort());
            RequestedAirFlow = airFlow;

            BuildColumns(mapping);
            ResultsGrid.ItemsSource = result.Candidates;
            PreviewImage.Source = _familyImage;
            InsertButton.IsEnabled = false;
            SetSelectedButton.IsEnabled = false;

            if (!string.IsNullOrEmpty(result.Note))
                StatusText.Text = result.Note;
            else if (result.Candidates.Count == 0)
                StatusText.Text = "None of the " + result.RowsExamined + " types in the catalogue is within "
                                  + tolerance.ToString("0.#") + "% on both figures. Widen the tolerance.";
            else
                StatusText.Text = result.Candidates.Count + " of " + result.RowsExamined
                                  + " catalogue types are within " + tolerance.ToString("0.#") + "%."
                                  + (result.NotLoaded > 0
                                        ? "  " + result.NotLoaded + " of them are not in this model yet and "
                                          + "will be loaded when inserted."
                                        : string.Empty);

            if (result.Candidates.Count > 0) ResultsGrid.SelectedIndex = 0;
        }

        private FanSort SelectedSort()
        {
            switch (SortCombo.SelectedIndex)
            {
                case 1: return FanSort.LowestSfp;
                case 2: return FanSort.LowestSound;
                case 3: return FanSort.LowestPower;
                default: return FanSort.BestMatch;
            }
        }

        private string Describe(ForgeTypeId spec)
        {
            string symbol = RevitUnits.Symbol(_units, spec);
            return string.IsNullOrEmpty(symbol) ? "this project's units" : symbol;
        }

        // ── Results ───────────────────────────────────────────────────────────

        private void OnResultSelected(object sender, SelectionChangedEventArgs e)
        {
            InsertButton.IsEnabled = ResultsGrid.SelectedItem is FanCandidate;
            SetSelectedButton.IsEnabled = InsertButton.IsEnabled;
        }

        private void OnResultDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (ResultsGrid.SelectedItem is FanCandidate) Accept(false);
        }

        private void OnInsert(object sender, RoutedEventArgs e)
        {
            Accept(false);
        }

        /// <summary>
        /// Same choice, applied to fans that are already placed. Also handled by
        /// the command: the model selection, or a pick, has to happen with this
        /// dialog closed.
        /// </summary>
        private void OnSetSelected(object sender, RoutedEventArgs e)
        {
            Accept(true);
        }

        /// <summary>
        /// Hand the choice back and close. The instance is placed by the command,
        /// not here: picking a point needs the modal dialog out of the way.
        /// </summary>
        private void Accept(bool applyToSelection)
        {
            var candidate = ResultsGrid.SelectedItem as FanCandidate;
            if (candidate == null) return;
            SelectedCandidate = candidate;
            SelectedMapping = Mapping;
            ApplyToSelection = applyToSelection;
            DialogResult = true;
        }

        // ── Options ───────────────────────────────────────────────────────────

        private void OnOptions(object sender, RoutedEventArgs e)
        {
            string previous = Mapping == null ? null : Mapping.FamilyName;

            var options = new OptionsWindow(_doc, _settings, null) { Owner = this };
            if (options.ShowDialog() != true) return;

            _settings = options.Settings;
            if (!_settings.Save())
                Warn("The options could not be saved to disk, so they apply to this Revit session only."
                     + "\n\nTried: " + FanSettings.CurrentLocation);

            ToleranceBox.Text = _settings.TolerancePercent.ToString("0.#", CultureInfo.CurrentCulture);
            FillSystemTypes();
            LoadFamilies(previous);
        }

        private void OnBannerClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            WindowSupport.OpenUpdatePage();
        }

        private void Warn(string text)
        {
            MessageBox.Show(this, text, Brand.FullProductName,
                            MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
