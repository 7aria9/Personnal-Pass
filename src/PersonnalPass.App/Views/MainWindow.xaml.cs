using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using PersonnalPass.App.Services;
using PersonnalPass.Core.Vault;

namespace PersonnalPass.App.Views;

public partial class MainWindow : Window
{
    /// <summary>Verrouillage automatique après cette durée sans activité.</summary>
    private static readonly TimeSpan IdleLock = TimeSpan.FromMinutes(5);

    /// <summary>Durée d'affichage d'un mot de passe révélé dans la liste.</summary>
    private static readonly TimeSpan RevealDuration = TimeSpan.FromSeconds(10);

    private readonly VaultSession _session;
    private readonly ObservableCollection<VaultEntry> _items = [];
    private readonly ICollectionView _view;
    private readonly DispatcherTimer _idleTimer;
    private bool _locking;

    /// <summary>Mots de passe actuellement affichés en clair dans la liste, avec leur minuterie de masquage.</summary>
    private readonly Dictionary<TextBlock, RevealState> _reveals = [];

    private sealed record RevealState(DispatcherTimer Timer, string Text, System.Windows.Media.Brush Foreground, System.Windows.Media.FontFamily Font);

    public MainWindow(VaultSession session)
    {
        InitializeComponent();
        _session = session;

        _view = CollectionViewSource.GetDefaultView(_items);
        _view.SortDescriptions.Add(new SortDescription(nameof(VaultEntry.Name), ListSortDirection.Ascending));
        _view.Filter = Matches;
        EntriesList.ItemsSource = _view;

        _idleTimer = new DispatcherTimer { Interval = IdleLock };
        _idleTimer.Tick += (_, _) => Lock(automatic: true);
        _idleTimer.Start();
        PreviewMouseMove += (_, _) => ResetIdle();
        PreviewKeyDown += (_, _) => ResetIdle();
        SystemEvents.SessionSwitch += OnSessionSwitch;

        InputBindings.Add(new KeyBinding(new RelayCommand(() => Lock(automatic: false)), Key.L, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => Add_Click(this, new RoutedEventArgs())), Key.N, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => SearchBox.Focus()), Key.F, ModifierKeys.Control));

        Reload();
    }

    // ------------------------------------------------------------------ liste

    private void Reload(Guid? select = null)
    {
        HideAllPasswords();
        _items.Clear();
        foreach (var entry in _session.Entries) _items.Add(entry);
        if (select is { } id)
        {
            EntriesList.SelectedItem = _items.FirstOrDefault(e => e.Id == id);
            if (EntriesList.SelectedItem is not null) EntriesList.ScrollIntoView(EntriesList.SelectedItem);
        }
        UpdateState();
    }

    private bool Matches(object item)
    {
        var text = SearchBox.Text.Trim();
        if (text.Length == 0) return true;
        var e = (VaultEntry)item;
        return e.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)
            || e.Login.Contains(text, StringComparison.CurrentCultureIgnoreCase);
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _view.Refresh();
        UpdateState();
    }

    private void UpdateState()
    {
        var visible = _view.Cast<object>().Count();
        EmptyState.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _items.Count == 0
            ? "Aucun enregistrement pour l'instant. Cliquez sur « ＋ Ajouter » ou « ⬇ Importer CSV »."
            : "Aucun résultat pour cette recherche.";
        StatCount.Text = _items.Count.ToString();
        StatLabel.Text = _items.Count > 1 ? "enregistrements" : "enregistrement";
    }

    // ------------------------------------------------------------------ actions

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new EntryWindow { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var entry = _session.Add(dialog.EntryName, dialog.EntryLogin, dialog.EntryPassword);
        Reload(entry.Id);
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var count = ImportWindow.Prompt(this, _session);
        if (count == 0) return;
        Reload();
        StatusText.Text = $"{count} enregistrement(s) importé(s).";
    }

    private void Edit_Click(object sender, RoutedEventArgs e) => Edit(EntryFrom(sender));

    private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Pas d'édition si le double-clic tombe sur un des boutons de la carte.
        if (e.OriginalSource is DependencyObject source && FindParent<ButtonBase>(source) is null
            && ItemsControl.ContainerFromElement(EntriesList, source) is ListBoxItem item)
            Edit(item.DataContext as VaultEntry);
    }

    private void EditSelected_Click(object sender, RoutedEventArgs e) => Edit(SelectedOrWarn());

    private void DeleteSelected_Click(object sender, RoutedEventArgs e) => Delete(SelectedOrWarn());

    private VaultEntry? SelectedOrWarn()
    {
        if (EntriesList.SelectedItem is VaultEntry entry) return entry;
        StatusText.Text = "Sélectionnez d'abord un enregistrement.";
        return null;
    }

    private void List_KeyDown(object sender, KeyEventArgs e)
    {
        if (EntriesList.SelectedItem is not VaultEntry entry) return;
        switch (e.Key)
        {
            case Key.Enter:
                Edit(entry);
                e.Handled = true;
                break;
            case Key.Delete:
                Delete(entry);
                e.Handled = true;
                break;
            case Key.C when Keyboard.Modifiers == ModifierKeys.Control:
                Copy(entry.Password, "Mot de passe");
                e.Handled = true;
                break;
            case Key.B when Keyboard.Modifiers == ModifierKeys.Control:
                Copy(entry.Login, "Identifiant");
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Clic droit sur l'identifiant ou sur le mot de passe d'une carte : copie directe de la valeur,
    /// comme dans l'ancienne version WinDev.
    /// </summary>
    private void List_RightClick(object sender, MouseButtonEventArgs e)
    {
        var target = e.OriginalSource as DependencyObject;
        while (target is not null and not ListBoxItem)
        {
            if (target is FrameworkElement { Tag: string tag, DataContext: VaultEntry entry } && tag is "login" or "password")
            {
                if (tag == "login") Copy(entry.Login, "Identifiant");
                else Copy(entry.Password, "Mot de passe");
                EntriesList.SelectedItem = entry;
                e.Handled = true;
                return;
            }
            target = target is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(target)
                : LogicalTreeHelper.GetParent(target);
        }
    }

    private static T? FindParent<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null and not T)
            element = element is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        return element as T;
    }

    private void Edit(VaultEntry? entry)
    {
        if (entry is null) return;
        var dialog = new EntryWindow(entry) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var updated = entry.Clone();
        updated.Name = dialog.EntryName;
        updated.Login = dialog.EntryLogin;
        updated.Password = dialog.EntryPassword;
        _session.Update(updated);
        Reload(entry.Id);
    }

    private void Delete_Click(object sender, RoutedEventArgs e) => Delete(EntryFrom(sender));

    private void Delete(VaultEntry? entry)
    {
        if (entry is null) return;
        var answer = Dialog.Show(this, $"Supprimer définitivement « {entry.Name} » ?", "Supprimer",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        _session.Remove(entry.Id);
        Reload();
    }

    private void CopyLogin_Click(object sender, RoutedEventArgs e) => Copy(EntryFrom(sender)?.Login, "Identifiant");
    private void CopyPassword_Click(object sender, RoutedEventArgs e) => Copy(EntryFrom(sender)?.Password, "Mot de passe");

    private void Copy(string? value, string what)
    {
        if (string.IsNullOrEmpty(value)) return;
        var isPassword = what == "Mot de passe";
        if (!SecureClipboard.Copy(value, autoClear: isPassword))
            StatusText.Text = "Le presse-papiers est occupé, réessayez.";
        else
            StatusText.Text = isPassword
                ? $"Mot de passe copié. Le presse-papiers sera vidé dans {SecureClipboard.ClearDelay.TotalSeconds:0} secondes."
                : $"{what} copié dans le presse-papiers.";
    }

    // ------------------------------------------------------------------ affichage rapide du mot de passe

    /// <summary>
    /// Bouton « œil » d'une carte : affiche le mot de passe en clair pendant <see cref="RevealDuration"/>,
    /// puis le masque. Un second clic le masque tout de suite.
    /// </summary>
    private void ShowPassword_Click(object sender, RoutedEventArgs e)
    {
        if (EntryFrom(sender) is not { } entry || sender is not DependencyObject button) return;
        if (FindParent<ListBoxItem>(button) is not { } card
            || FindDescendant<TextBlock>(card, t => t.Tag as string == "passwordText") is not { } text) return;

        if (_reveals.ContainsKey(text))
        {
            HidePassword(text);
            return;
        }

        var timer = new DispatcherTimer { Interval = RevealDuration };
        timer.Tick += (_, _) => HidePassword(text);
        _reveals[text] = new RevealState(timer, text.Text, text.Foreground, text.FontFamily);

        text.Text = "🔑  " + entry.Password;
        text.Foreground = (System.Windows.Media.Brush)FindResource("Text");
        text.FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont");
        text.ToolTip = entry.Password;
        timer.Start();
        StatusText.Text = $"Mot de passe de « {entry.Name} » affiché pendant {RevealDuration.TotalSeconds:0} secondes.";
    }

    private void HidePassword(TextBlock text)
    {
        if (!_reveals.Remove(text, out var state)) return;
        state.Timer.Stop();
        text.Text = state.Text;
        text.Foreground = state.Foreground;
        text.FontFamily = state.Font;
        text.ToolTip = null;
    }

    private void HideAllPasswords()
    {
        foreach (var text in _reveals.Keys.ToList()) HidePassword(text);
    }

    private static T? FindDescendant<T>(DependencyObject parent, Func<T, bool> match) where T : DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T found && match(found)) return found;
            if (FindDescendant(child, match) is { } deeper) return deeper;
        }
        return null;
    }

    private static VaultEntry? EntryFrom(object sender) => (sender as FrameworkElement)?.DataContext as VaultEntry;

    // ------------------------------------------------------------------ sécurité

    private void Security_Click(object sender, RoutedEventArgs e)
    {
        var menu = SecurityButton.ContextMenu;
        menu.PlacementTarget = SecurityButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void Lock_Click(object sender, RoutedEventArgs e) => Lock(automatic: false);

    private void ChangeCredentials_Click(object sender, RoutedEventArgs e)
    {
        if (ChangeCredentialsWindow.Prompt(this, _session))
            StatusText.Text = "Identifiants du coffre modifiés.";
    }

    private void NewRecoveryKit_Click(object sender, RoutedEventArgs e)
    {
        var answer = Dialog.Show(this,
            "Un nouveau fichier et un nouveau code de récupération vont être générés.\n\n" +
            "L'ancien kit reste valable : détruisez-le si vous pensez qu'il a été compromis.\n\nContinuer ?",
            "Nouveau kit de récupération", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        RecoveryKitWindow.ShowKit(this, _session.CreateRecoveryKit(), firstTime: false);
    }

    private void Backup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Sauvegarder le coffre",
            Filter = "Coffre Personnal-Pass (*.ppv)|*.ppv",
            FileName = $"PersonnalPass-{DateTime.Now:yyyy-MM-dd}.ppv",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.Copy(_session.FilePath, dialog.FileName, overwrite: true);
            StatusText.Text = "Sauvegarde enregistrée (toujours chiffrée).";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialog.Show(this, ex.Message, "Sauvegarde impossible", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ResetIdle()
    {
        _idleTimer.Stop();
        _idleTimer.Start();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
            Dispatcher.BeginInvoke(() => Lock(automatic: true));
    }

    private void Lock(bool automatic)
    {
        if (_locking) return;
        // Une fenêtre de saisie est ouverte : on ne la ferme pas brutalement, on retentera plus tard.
        if (automatic && OwnedWindows.Count > 0)
        {
            ResetIdle();
            return;
        }
        _locking = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _idleTimer.Stop();
        HideAllPasswords();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SecureClipboard.ClearIfOurs();
        _items.Clear();
        _session.Dispose();
        base.OnClosed(e);

        if (_locking) App.Current.ShowUnlockFlow();
        else App.Current.Shutdown();
    }
}
