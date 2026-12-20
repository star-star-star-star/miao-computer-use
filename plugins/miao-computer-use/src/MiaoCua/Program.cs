using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;
using MiaoCua.Agent;
using MiaoCua.Mcp;
using MiaoCua.Runtime;
using MiaoCua.Services;
using MiaoCua.Windows;

namespace MiaoCua;

internal static class Program
{
    private const string Version = "0.2.1";

    [STAThread]
    private static int Main(string[] args)
    {
        WindowManager.EnablePerMonitorDpiAwareness();
        var mode = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "--mcp";
        return mode switch
        {
            "--mcp" => RunMcp(),
            "--demo-window" => RunDemoWindow(args.Skip(1).ToArray()),
            "--task-window" => RunTaskWindow(args.Skip(1).ToArray()),
            "--version" => PrintVersion(),
            "--help" or "-h" or "/?" => PrintHelp(),
            _ => PrintUnknownMode(mode),
        };
    }

    private static int RunMcp()
    {
        using var metrics = new MetricsCollector();
        var windows = new WindowManager();
        var captures = new CaptureManager(windows);
        using var service = new CuaService(windows, captures, metrics);
        using var media = new SystemMediaControlAdapter();
        using var agent = new InternalAgentRunner(service, metrics, media: media);
        var router = new CompositeCuaToolService(service, agent, metrics);
        using var lease = new SingleInstanceLease();
        var server = new McpServer(router, Version, lease);
        if (Environment.GetEnvironmentVariable("MIAO_CUA_DISABLE_PREWARM") is not ("1" or "true" or "TRUE"))
        {
            Task.Run(() =>
            {
                try
                {
                    WgcRuntime.EnsureInitialized();
                }
                catch
                {
                    // Capture will report WGC unavailability when a tool actually requests it.
                }
            });
        }
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        return server.RunAsync(cancellation.Token).GetAwaiter().GetResult();
    }

    private static int RunDemoWindow(string[] args)
    {
        var durationSeconds = 60;
        string? title = null;
        var animate = false;
        var animateLarge = false;
        var skeletonMs = 0;
        var formWidth = 640;
        var formHeight = 420;
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--duration" && index + 1 < args.Length &&
                int.TryParse(args[index + 1], out var parsedDuration))
            {
                durationSeconds = Math.Max(0, parsedDuration);
                index++;
            }
            else if (args[index] == "--title" && index + 1 < args.Length)
            {
                title = args[index + 1];
                index++;
            }
            else if (args[index] == "--animate")
            {
                animate = true;
            }
            else if (args[index] == "--animate-large")
            {
                animateLarge = true;
            }
            else if (args[index] == "--skeleton-ms" && index + 1 < args.Length &&
                int.TryParse(args[index + 1], out var parsedSkeletonMs))
            {
                skeletonMs = Math.Clamp(parsedSkeletonMs, 0, 30000);
                index++;
            }
            else if (args[index] == "--width" && index + 1 < args.Length &&
                int.TryParse(args[index + 1], out var parsedWidth))
            {
                formWidth = Math.Clamp(parsedWidth, 320, 4000);
                index++;
            }
            else if (args[index] == "--height" && index + 1 < args.Length &&
                int.TryParse(args[index + 1], out var parsedHeight))
            {
                formHeight = Math.Clamp(parsedHeight, 240, 3000);
                index++;
            }
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var counter = 0;
        using var form = new Form
        {
            Text = title ?? $"Miao CUA Demo {Environment.ProcessId}",
            Width = formWidth,
            Height = formHeight,
            StartPosition = FormStartPosition.Manual,
            Left = 60,
            Top = 60,
            BackColor = Color.White,
        };

        var clockLabel = new Label
        {
            Name = "clockLabel",
            AutoSize = true,
            Location = new Point(24, 20),
            Font = new Font("Segoe UI", 11),
            Text = "tick 0",
        };
        var counterLabel = new Label
        {
            Name = "counterLabel",
            AutoSize = true,
            Location = new Point(24, 64),
            Font = new Font("Segoe UI", 14, FontStyle.Bold),
            Text = "Clicks: 0",
        };
        var clickButton = new Button
        {
            Name = "demoButton",
            AccessibleName = "Demo click button",
            Text = "Click me",
            Location = new Point(24, 110),
            Size = new Size(160, 40),
        };
        clickButton.Click += (_, _) =>
        {
            counter++;
            counterLabel.Text = $"Clicks: {counter}";
        };
        var textBox = new TextBox
        {
            Name = "demoText",
            AccessibleName = "Demo text input",
            Location = new Point(24, 170),
            Size = new Size(360, 32),
            Font = new Font("Segoe UI", 12),
            PlaceholderText = "Type here",
        };
        var checkBox = new CheckBox
        {
            Name = "demoCheck",
            AccessibleName = "Demo checkbox",
            AutoSize = true,
            Location = new Point(24, 220),
            Text = "Toggle me",
        };
        var statusLabel = new Label
        {
            Name = "statusLabel",
            AccessibleName = "Demo status",
            AutoSize = true,
            Location = new Point(24, 260),
            ForeColor = Color.DimGray,
            Text = "Low-latency computer-use test surface",
        };
        var animatedPanel = new Panel
        {
            Name = "animatedPanel",
            Location = new Point(420, 105),
            Size = new Size(180, 180),
            BackColor = Color.FromArgb(66, 133, 244),
            Visible = animateLarge,
        };
        form.Controls.AddRange(new Control[]
        {
            clockLabel,
            counterLabel,
            clickButton,
            textBox,
            checkBox,
            statusLabel,
            animatedPanel,
        });

        var tick = 0;
        var clockTimer = new System.Windows.Forms.Timer { Interval = 25 };
        clockTimer.Tick += (_, _) =>
        {
            tick++;
            clockLabel.Text = $"tick {tick} • {DateTime.Now:HH:mm:ss.fff}";
            if (animateLarge)
            {
                var colors = new[]
                {
                    Color.FromArgb(66, 133, 244),
                    Color.FromArgb(219, 68, 55),
                    Color.FromArgb(15, 157, 88),
                    Color.FromArgb(244, 180, 0),
                };
                animatedPanel.BackColor = colors[tick % colors.Length];
                animatedPanel.Left = 420 + ((tick % 8) * 8);
            }
        };
        if (animate || animateLarge)
        {
            clockTimer.Start();
        }
        else
        {
            clockLabel.Text = "static demo window";
        }

        System.Windows.Forms.Timer? skeletonTimer = null;
        if (skeletonMs > 0)
        {
            var skeletonPanel = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(250, 250, 250),
            };
            skeletonPanel.Paint += (_, eventArgs) =>
            {
                using var brush = new SolidBrush(Color.FromArgb(238, 238, 238));
                var width = skeletonPanel.ClientSize.Width;
                var height = skeletonPanel.ClientSize.Height;
                eventArgs.Graphics.FillRectangle(brush, 20, 18, Math.Max(80, width / 5), 14);
                for (var index = 0; index < 6; index++)
                {
                    eventArgs.Graphics.FillRectangle(
                        brush,
                        20 + index * Math.Max(76, width / 7),
                        56,
                        56,
                        16);
                }

                eventArgs.Graphics.FillRectangle(
                    brush,
                    20,
                    92,
                    Math.Max(120, width - 40),
                    Math.Max(90, height - 132));
                eventArgs.Graphics.FillRectangle(
                    brush,
                    44,
                    124,
                    Math.Max(120, width / 2),
                    28);
            };
            form.Controls.Add(skeletonPanel);
            skeletonPanel.BringToFront();
            skeletonTimer = new System.Windows.Forms.Timer { Interval = skeletonMs };
            skeletonTimer.Tick += (_, _) =>
            {
                skeletonTimer?.Stop();
                form.Controls.Remove(skeletonPanel);
                skeletonPanel.Dispose();
                form.BackColor = Color.White;
                form.Refresh();
            };
            skeletonTimer.Start();
        }

        form.Shown += (_, _) =>
        {
            var payload = JsonSerializer.Serialize(
                new
                {
                    ready = true,
                    pid = Environment.ProcessId,
                    hwnd = form.Handle.ToInt64(),
                    title = form.Text,
                    width = form.Width,
                    height = form.Height,
                    client_width = form.ClientSize.Width,
                    client_height = form.ClientSize.Height,
                    animate,
                },
                JsonDefaults.Snake);
            Console.Out.WriteLine(payload);
            Console.Out.Flush();
        };

        System.Windows.Forms.Timer? closeTimer = null;
        if (durationSeconds > 0)
        {
            closeTimer = new System.Windows.Forms.Timer { Interval = durationSeconds * 1000 };
            closeTimer.Tick += (_, _) =>
            {
                closeTimer?.Stop();
                form.Close();
            };
            closeTimer.Start();
        }

        Application.Run(form);
        clockTimer.Stop();
        clockTimer.Dispose();
        skeletonTimer?.Stop();
        skeletonTimer?.Dispose();
        closeTimer?.Stop();
        closeTimer?.Dispose();
        return 0;
    }

    private static int RunTaskWindow(string[] args)
    {
        var durationSeconds = 120;
        string? title = null;
        string? statePath = null;
        string? metaPath = null;
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--duration" && index + 1 < args.Length &&
                int.TryParse(args[index + 1], out var parsedDuration))
            {
                durationSeconds = Math.Max(0, parsedDuration);
                index++;
            }
            else if (args[index] == "--title" && index + 1 < args.Length)
            {
                title = args[index + 1];
                index++;
            }
            else if (args[index] == "--state-path" && index + 1 < args.Length)
            {
                statePath = args[index + 1];
                index++;
            }
            else if (args[index] == "--meta-path" && index + 1 < args.Length)
            {
                metaPath = args[index + 1];
                index++;
            }
        }

        statePath ??= Path.Combine(
            Path.GetTempPath(),
            $"miao_task_state_{Environment.ProcessId}.json");
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var stateGate = new object();
        var submissions = 0;
        using var form = new Form
        {
            Text = title ?? $"Miao Task Window {Environment.ProcessId}",
            Width = 760,
            Height = 580,
            StartPosition = FormStartPosition.Manual,
            Left = 80,
            Top = 60,
            BackColor = Color.White,
        };

        var heading = new Label
        {
            AutoSize = true,
            Location = new Point(24, 18),
            Font = new Font("Segoe UI", 16, FontStyle.Bold),
            Text = "Customer intake",
        };
        var nameLabel = new Label { AutoSize = true, Location = new Point(24, 64), Text = "Name" };
        var nameInput = new TextBox
        {
            Name = "nameInput",
            AccessibleName = "Name input",
            Location = new Point(24, 86),
            Size = new Size(300, 30),
            Font = new Font("Segoe UI", 11),
            PlaceholderText = "Customer name",
        };
        var emailLabel = new Label { AutoSize = true, Location = new Point(24, 126), Text = "Email" };
        var emailInput = new TextBox
        {
            Name = "emailInput",
            AccessibleName = "Email input",
            Location = new Point(24, 148),
            Size = new Size(300, 30),
            Font = new Font("Segoe UI", 11),
            PlaceholderText = "Customer email",
        };
        var expressCheck = new CheckBox
        {
            Name = "expressCheck",
            AccessibleName = "Express shipping",
            AutoSize = true,
            Location = new Point(24, 194),
            Text = "Express shipping",
            Font = new Font("Segoe UI", 10),
        };
        var submitButton = new Button
        {
            Name = "submitButton",
            AccessibleName = "Submit order",
            Location = new Point(24, 232),
            Size = new Size(160, 40),
            Text = "Submit",
            Font = new Font("Segoe UI", 10),
        };
        var statusLabel = new Label
        {
            Name = "statusLabel",
            AutoSize = true,
            Location = new Point(24, 288),
            Font = new Font("Segoe UI", 10),
            Text = "Status: draft",
        };
        var listHeading = new Label
        {
            AutoSize = true,
            Location = new Point(380, 64),
            Font = new Font("Segoe UI", 12, FontStyle.Bold),
            Text = "Items",
        };
        var searchInput = new TextBox
        {
            Name = "searchInput",
            AccessibleName = "Search items",
            Location = new Point(380, 92),
            Size = new Size(320, 30),
            Font = new Font("Segoe UI", 11),
            PlaceholderText = "Search items and press Enter",
        };
        var itemList = new ListBox
        {
            Name = "itemList",
            AccessibleName = "Item list",
            Location = new Point(380, 134),
            Size = new Size(320, 240),
            Font = new Font("Segoe UI", 10),
            IntegralHeight = false,
        };
        for (var item = 1; item <= 20; item++)
        {
            itemList.Items.Add($"Item {item:D2}");
        }

        var listStatus = new Label
        {
            Name = "listStatus",
            AutoSize = true,
            Location = new Point(380, 386),
            Font = new Font("Segoe UI", 10),
            Text = "Selected: none",
        };
        var hintLabel = new Label
        {
            AutoSize = true,
            Location = new Point(24, 420),
            ForeColor = Color.DimGray,
            Text = "Miao local A/B task surface",
        };
        form.Controls.AddRange(new Control[]
        {
            heading,
            nameLabel,
            nameInput,
            emailLabel,
            emailInput,
            expressCheck,
            submitButton,
            statusLabel,
            listHeading,
            searchInput,
            itemList,
            listStatus,
            hintLabel,
        });

        void WriteState()
        {
            lock (stateGate)
            {
                var directory = Path.GetDirectoryName(statePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var selected = itemList.SelectedItem?.ToString() ?? "none";
                var payload = JsonSerializer.Serialize(
                    new
                    {
                        name = nameInput.Text.Trim(),
                        email = emailInput.Text.Trim(),
                        express = expressCheck.Checked,
                        status = statusLabel.Text,
                        selected,
                        submissions,
                    },
                    JsonDefaults.Snake);
                File.WriteAllText(statePath, payload);
            }
        }

        submitButton.Click += (_, _) =>
        {
            var name = nameInput.Text.Trim();
            var email = emailInput.Text.Trim();
            if (name.Length == 0)
            {
                statusLabel.Text = "Status: error name required";
            }
            else if (email.Length == 0)
            {
                statusLabel.Text = "Status: error email required";
            }
            else
            {
                submissions++;
                statusLabel.Text =
                    $"Status: submitted {name} <{email}> express={expressCheck.Checked}";
            }

            WriteState();
        };
        expressCheck.CheckedChanged += (_, _) => WriteState();
        itemList.SelectedIndexChanged += (_, _) =>
        {
            var selected = itemList.SelectedItem?.ToString();
            listStatus.Text = selected is null ? "Selected: none" : $"Selected: {selected}";
            WriteState();
        };
        searchInput.KeyDown += (_, eventArgs) =>
        {
            if (eventArgs.KeyCode != Keys.Enter)
            {
                return;
            }

            eventArgs.SuppressKeyPress = true;
            var query = searchInput.Text.Trim();
            string? match = null;
            foreach (var item in itemList.Items)
            {
                var text = item?.ToString() ?? "";
                if (query.Length > 0 && text.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    match = text;
                    break;
                }
            }

            if (match is null)
            {
                itemList.ClearSelected();
                listStatus.Text = "Selected: none";
            }
            else
            {
                itemList.SelectedItem = match;
                var matchIndex = itemList.Items.IndexOf(match);
                itemList.TopIndex = Math.Max(0, matchIndex - 2);
                listStatus.Text = $"Selected: {match}";
            }

            WriteState();
        };

        form.Shown += (_, _) =>
        {
            WriteState();
            var controls = new Dictionary<string, ControlPoint>();
            void AddControl(Control control)
            {
                var center = control.PointToScreen(new Point(control.Width / 2, control.Height / 2));
                controls[control.Name] = new ControlPoint(center.X, center.Y);
            }

            AddControl(nameInput);
            AddControl(emailInput);
            AddControl(expressCheck);
            AddControl(submitButton);
            AddControl(searchInput);
            AddControl(itemList);

            var payload = JsonSerializer.Serialize(
                new
                {
                    ready = true,
                    pid = Environment.ProcessId,
                    hwnd = form.Handle.ToInt64(),
                    title = form.Text,
                    state_path = statePath,
                    client_width = form.ClientSize.Width,
                    client_height = form.ClientSize.Height,
                    controls,
                },
                JsonDefaults.Snake);
            if (!string.IsNullOrEmpty(metaPath))
            {
                var metaDirectory = Path.GetDirectoryName(metaPath);
                if (!string.IsNullOrEmpty(metaDirectory))
                {
                    Directory.CreateDirectory(metaDirectory);
                }

                File.WriteAllText(metaPath, payload);
            }

            Console.Out.WriteLine(payload);
            Console.Out.Flush();
        };

        System.Windows.Forms.Timer? closeTimer = null;
        if (durationSeconds > 0)
        {
            closeTimer = new System.Windows.Forms.Timer { Interval = durationSeconds * 1000 };
            closeTimer.Tick += (_, _) =>
            {
                closeTimer?.Stop();
                form.Close();
            };
            closeTimer.Start();
        }

        Application.Run(form);
        closeTimer?.Stop();
        closeTimer?.Dispose();
        return 0;
    }

    private static int PrintVersion()
    {
        Console.WriteLine($"miao-computer-use {Version}");
        return 0;
    }

    private static int PrintHelp()
    {
        Console.WriteLine(
            "miao-computer-use\n" +
            "  --mcp                     Run the MCP stdio server (default).\n" +
            "  --demo-window [--duration 60] [--title NAME] [--width 640] [--height 420] [--skeleton-ms 0]\n" +
            "                            Open a self-contained test window.\n" +
            "                            Add --animate for a 40 Hz changing label or --skeleton-ms\n" +
            "                            to show a static loading skeleton briefly; --animate-large\n" +
            "                            adds a large changing test panel.\n" +
            "  --task-window [--duration 120] [--title NAME] [--state-path FILE] [--meta-path FILE]\n" +
            "                            Open the multi-control A/B task window.\n" +
            "  --version                 Print version.\n" +
            "  --help                    Show this help.");
        return 0;
    }

    private static int PrintUnknownMode(string mode)
    {
        Console.Error.WriteLine($"Unknown mode '{mode}'. Use --help.");
        return 2;
    }

    private sealed record ControlPoint(int X, int Y);
}
