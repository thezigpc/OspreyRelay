namespace OspreyRelay.EdgeApp.Forms;

/// <summary>Small layout helpers for Edge's dialogs: a label above each field, top to bottom.</summary>
internal static class EdgeUi
{
    public static readonly Font Body = new("Segoe UI", 9);
    public static readonly Font Hint = new("Segoe UI", 8.5f);

    public static Label Caption(Control parent, string text, ref int y, int x = 12)
    {
        var l = new Label { Text = text, Location = new Point(x, y), AutoSize = true, Font = Body };
        parent.Controls.Add(l);
        y += 20;
        return l;
    }

    public static TextBox Text(Control parent, string caption, ref int y, int width = 440, string placeholder = "")
    {
        Caption(parent, caption, ref y);
        var t = new TextBox { Location = new Point(12, y), Width = width, Font = Body, PlaceholderText = placeholder };
        parent.Controls.Add(t);
        y += 30;
        return t;
    }

    public static ComboBox Combo(Control parent, string caption, ref int y, params string[] items)
    {
        Caption(parent, caption, ref y);
        var c = new ComboBox { Location = new Point(12, y), Width = 440, DropDownStyle = ComboBoxStyle.DropDownList, Font = Body };
        c.Items.AddRange(items);
        parent.Controls.Add(c);
        y += 30;
        return c;
    }

    public static CheckBox Check(Control parent, string text, ref int y)
    {
        var c = new CheckBox { Text = text, Location = new Point(12, y), AutoSize = true, Font = Body };
        parent.Controls.Add(c);
        y += 26;
        return c;
    }

    public static Label Note(Control parent, string text, ref int y, int height = 34)
    {
        var l = new Label
        {
            Text = text, Location = new Point(12, y), AutoSize = false, Width = 460, Height = height,
            ForeColor = Color.DimGray, Font = Hint
        };
        parent.Controls.Add(l);
        y += height + 4;
        return l;
    }

    /// <summary>A text box with a Browse… button that opens the shared folder picker.</summary>
    public static TextBox FolderField(Control parent, string caption, ref int y, string placeholder)
    {
        Caption(parent, caption, ref y);
        var t = new TextBox { Location = new Point(12, y), Width = 350, Font = Body, PlaceholderText = placeholder };
        var b = new Button { Text = "Browse…", Location = new Point(368, y - 1), Width = 84, Font = Body };
        b.Click += (_, _) =>
        {
            var start = t.Text.Contains('%') ? t.Text[..t.Text.IndexOf('%')] : t.Text;
            using var picker = new UI.Forms.PathPickerDialog("Select folder", start, folderOnly: true);
            if (picker.ShowDialog(parent.FindForm()) == DialogResult.OK && picker.SelectedFolder != null)
                t.Text = picker.SelectedFolder;
        };
        parent.Controls.Add(t);
        parent.Controls.Add(b);
        y += 30;
        return t;
    }

    public static (Button ok, Button cancel) OkCancel(Form form, int y)
    {
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(290, y), Width = 80, Font = Body };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(376, y), Width = 80, Font = Body };
        form.Controls.Add(ok);
        form.Controls.Add(cancel);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return (ok, cancel);
    }

    public static void Dialog(Form form, string title, int height)
    {
        form.Text = title;
        form.FormBorderStyle = FormBorderStyle.FixedDialog;
        form.MaximizeBox = form.MinimizeBox = false;
        form.StartPosition = FormStartPosition.CenterParent;
        form.ClientSize = new Size(476, height);
        form.Font = Body;
    }
}
