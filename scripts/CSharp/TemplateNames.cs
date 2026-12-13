using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UbiArtExplorer.Formats;

// Real names for animation templates (0xE9940D00 -> P_Ray_Hand04_L).
//
// Template keys are hashes, so the names come from a plain text list:
//
//     0xE9940D00 P_Ray_Hand04_L
//     E9940D00=P_Ray_Hand04_L      (also accepted)
//     # comment
//
// Lists are read from template_names.txt next to the executable, in the
// project folder (res://) and in the user data folder (user://). Names set
// inside the app are saved to user://template_names.txt.
public partial class Main
{
	private const string TemplateNamesFileName = "template_names.txt";

	// Everything that is known (all lists merged).
	private readonly Dictionary<uint, string> _templateNames = new();

	// Only what was typed or imported inside the app (saved back to disk).
	private readonly Dictionary<uint, string> _userTemplateNames = new();

	private AnimPatchBank? _templateListBank;
	private LineEdit? _templateNameEdit;

	private static string UserTemplateNamesPath =>
		ProjectSettings.GlobalizePath("user://" + TemplateNamesFileName);

	// -------------------------------------------------------------------
	// Loading
	// -------------------------------------------------------------------

	private void LoadTemplateNames()
	{
		_templateNames.Clear();
		_userTemplateNames.Clear();

		string[] candidates =
		{
			Path.Combine(AppContext.BaseDirectory, TemplateNamesFileName),
			ProjectSettings.GlobalizePath("res://" + TemplateNamesFileName),
			UserTemplateNamesPath
		};

		HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

		foreach (string candidate in candidates)
		{
			string full;

			try
			{
				full = Path.GetFullPath(candidate);
			}
			catch
			{
				continue;
			}

			if (!seen.Add(full) || !File.Exists(full))
				continue;

			bool isUserFile = string.Equals(
				full,
				Path.GetFullPath(UserTemplateNamesPath),
				StringComparison.OrdinalIgnoreCase);

			int count = MergeTemplateNamesFromFile(full, isUserFile);

			GD.Print("Template names: ", count, " from ", full);
		}
	}

	// Returns how many names were read.
	private int MergeTemplateNamesFromFile(string path, bool markAsUser)
	{
		int count = 0;

		foreach (string rawLine in File.ReadLines(path))
		{
			if (!TryParseTemplateNameLine(rawLine, out uint key, out string name))
				continue;

			_templateNames[key] = name;

			if (markAsUser)
				_userTemplateNames[key] = name;

			count++;
		}

		return count;
	}

	private static bool TryParseTemplateNameLine(
		string rawLine,
		out uint key,
		out string name)
	{
		key = 0;
		name = "";

		string line = rawLine.Trim().TrimStart('\uFEFF');

		if (line.Length == 0 ||
			line.StartsWith("#") ||
			line.StartsWith("//"))
		{
			return false;
		}

		int separator = line.IndexOfAny(new[] { ' ', '\t', '=', ',', ';' });

		if (separator <= 0)
			return false;

		string hex = line.Substring(0, separator);

		if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
			hex = hex.Substring(2);

		if (!uint.TryParse(
				hex,
				NumberStyles.HexNumber,
				CultureInfo.InvariantCulture,
				out key))
		{
			return false;
		}

		name = line
			.Substring(separator + 1)
			.Trim(' ', '\t', '=', ',', ';', '"');

		return name.Length > 0;
	}

	// -------------------------------------------------------------------
	// Lookup
	// -------------------------------------------------------------------

	private static bool TryGetTemplateKey(
		AnimPatchBank bank,
		int templateIndex,
		out uint key)
	{
		key = 0;

		int keyIndex = Array.IndexOf(bank.TemplateKeys.Values, templateIndex);

		if (keyIndex < 0 || keyIndex >= bank.TemplateKeys.Keys.Length)
			return false;

		key = bank.TemplateKeys.Keys[keyIndex];
		return true;
	}

	// "P_Ray_Hand04_L" when the name is known, otherwise "Template 35".
	private string GetTemplateName(AnimPatchBank bank, int templateIndex)
	{
		if (TryGetTemplateKey(bank, templateIndex, out uint key) &&
			_templateNames.TryGetValue(key, out string? name))
		{
			return name;
		}

		return "Template " + templateIndex;
	}

	// "P_Ray_Hand04_L  [0xE9940D00]"
	private string GetTemplateListLabel(AnimPatchBank bank, int templateIndex)
	{
		string label = GetTemplateName(bank, templateIndex);

		if (TryGetTemplateKey(bank, templateIndex, out uint key))
			label += "  [0x" + key.ToString("X8") + "]";

		return label;
	}

	private void RefreshTemplateListLabels()
	{
		AnimPatchBank? bank = _templateListBank;

		if (bank == null)
			return;

		for (int i = 0;
			i < bank.Templates.Length && i < _templateList.ItemCount;
			i++)
		{
			_templateList.SetItemText(i, GetTemplateListLabel(bank, i));
		}
	}

	// -------------------------------------------------------------------
	// UI: name box under the template list
	// -------------------------------------------------------------------

	private void AddTemplateNameControls(VBoxContainer templateLayout)
	{
		HBoxContainer row = new HBoxContainer();
		row.SizeFlagsHorizontal = SizeFlags.ExpandFill;

		_templateNameEdit = new LineEdit();
		_templateNameEdit.PlaceholderText = "Name for the selected template";
		_templateNameEdit.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		_templateNameEdit.CustomMinimumSize = new Vector2(80, 0);
		_templateNameEdit.TextSubmitted += _ => OnSetTemplateName();

		Button setButton = new Button();
		setButton.Text = "Set name";
		setButton.Pressed += OnSetTemplateName;

		Button importButton = new Button();
		importButton.Text = "Import names...";
		importButton.TooltipText =
			"Load a text list of lines like: 0xE9940D00 P_Ray_Hand04_L";
		importButton.Pressed += OnImportTemplateNames;

		row.AddChild(_templateNameEdit);
		row.AddChild(setButton);
		row.AddChild(importButton);

		templateLayout.AddChild(row);
	}

	private void OnSetTemplateName()
	{
		AnimPatchBank? bank = _templateListBank;

		if (bank == null || _templateNameEdit == null)
			return;

		int index = _selectedTemplateIndex;

		if (index < 0 ||
			index >= bank.Templates.Length ||
			!TryGetTemplateKey(bank, index, out uint key))
		{
			_statusLabel.Text = "Select a template first.";
			return;
		}

		string name = _templateNameEdit.Text.Trim();

		if (name.Length == 0)
		{
			_templateNames.Remove(key);
			_userTemplateNames.Remove(key);
		}
		else
		{
			_templateNames[key] = name;
			_userTemplateNames[key] = name;
		}

		SaveUserTemplateNames();
		RefreshTemplateListLabels();
		ShowTemplateDetails(index);
	}

	private void OnImportTemplateNames()
	{
		if (!DisplayServer.HasFeature(DisplayServer.Feature.NativeDialogFile))
		{
			_statusLabel.Text = "Native file dialogs are not supported.";
			return;
		}

		Error result = DisplayServer.FileDialogShow(
			"Import template names",
			"",
			"",
			false,
			DisplayServer.FileDialogMode.OpenFile,
			new[] { "*.txt,*.csv;Name lists", "*.*;All Files" },
			Callable.From<bool, string[], int>(OnTemplateNamesFileChosen),
			GetWindow().GetWindowId());

		if (result != Error.Ok)
			_statusLabel.Text = "Could not open the file dialog: " + result;
	}

	private void OnTemplateNamesFileChosen(
		bool status,
		string[] selectedPaths,
		int selectedFilterIndex)
	{
		if (!status || selectedPaths == null || selectedPaths.Length == 0)
			return;

		int total = 0;

		foreach (string path in selectedPaths)
		{
			try
			{
				// Imported names become the user's own, so they are saved.
				total += MergeTemplateNamesFromFile(path, true);
			}
			catch (Exception exception)
			{
				GD.PushWarning(
					"Could not read " + path + ": " + exception.Message);
			}
		}

		SaveUserTemplateNames();
		RefreshTemplateListLabels();

		if (_selectedTemplateIndex >= 0)
			ShowTemplateDetails(_selectedTemplateIndex);

		_statusLabel.Text = "Imported " + total + " template name(s).";
	}

	private void SaveUserTemplateNames()
	{
		try
		{
			StringBuilder text = new();
			text.AppendLine("# Template names: 0xKEY Name");

			List<uint> keys = new(_userTemplateNames.Keys);
			keys.Sort();

			foreach (uint key in keys)
			{
				text.AppendLine(
					"0x" + key.ToString("X8") + " " + _userTemplateNames[key]);
			}

			string path = UserTemplateNamesPath;
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.WriteAllText(path, text.ToString());
		}
		catch (Exception exception)
		{
			GD.PushWarning(
				"Could not save template names: " + exception.Message);
		}
	}
}
