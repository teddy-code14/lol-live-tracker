// Scrubby Live Tracker (LoLLiveTracker) — Mini tracker open-source ultra-léger pour League of Legends.
// 100% auditable, 1 seul fichier source (~30 Ko compilé), zéro dépendance externe.
//
// Ce programme :
//   1. Interroge uniquement l'API officielle locale LoL (https://127.0.0.1:2999/liveclientdata/allgamedata).
//   2. Enregistre localement en fin de partie un résumé JSON dans ./matches/.
//   3. Envoie ce JSON à votre compte Scrubby (https://scrubby.fr/api/tracker/ingest) si un token est défini.
//
// Ce qu'il NE fait JAMAIS :
//   - Aucun hook clavier / souris (zéro keylogger)
//   - Aucune capture d'écran, vidéo ou audio
//   - Aucune lecture mémoire ou injection dans League of Legends / Vanguard
//   - Aucun droit administrateur requis

using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LoLLiveTracker
{
    internal sealed class TrackerConfig
    {
        public string server_url = "https://scrubby.fr";
        public string tracker_token = "";
        public bool auto_upload = true;
    }

    internal sealed class ItemPending
    {
        public int ItemId;
        public string DisplayName;
        public double FirstSeenTime;
    }

    internal sealed class LiveInventoryTracker
    {
        private readonly double _confirmDelaySec;
        private Dictionary<int, int> _prevCounts;
        private readonly List<ItemPending> _pending = new List<ItemPending>();

        public LiveInventoryTracker(double confirmDelaySec)
        {
            _confirmDelaySec = confirmDelaySec;
        }

        public void Reset()
        {
            _prevCounts = null;
            _pending.Clear();
        }

        private static Dictionary<string, object> BuildEvent(ItemPending entry, string playerName)
        {
            Dictionary<string, object> ev = new Dictionary<string, object>();
            ev["EventID"] = (long)Math.Round(entry.FirstSeenTime * 1000.0);
            ev["EventName"] = "Item_Purchased";
            ev["EventTime"] = Math.Round(entry.FirstSeenTime, 2);
            ev["ItemId"] = entry.ItemId;
            ev["ItemName"] = entry.DisplayName;
            ev["PlayerName"] = playerName ?? "";
            return ev;
        }

        public List<Dictionary<string, object>> Update(IList itemsList, double currentTime, string playerName)
        {
            List<Dictionary<string, object>> confirmed = new List<Dictionary<string, object>>();
            Dictionary<int, int> curCounts = new Dictionary<int, int>();
            Dictionary<int, string> idToName = new Dictionary<int, string>();

            if (itemsList != null)
            {
                for (int i = 0; i < itemsList.Count; i++)
                {
                    Dictionary<string, object> it = itemsList[i] as Dictionary<string, object>;
                    if (it == null) continue;
                    int iid = Program.GetInt(it, "itemID", 0);
                    if (iid <= 0) continue;
                    int cur = 0;
                    curCounts.TryGetValue(iid, out cur);
                    curCounts[iid] = cur + 1;
                    string disp = Program.GetString(it, "displayName");
                    idToName[iid] = string.IsNullOrEmpty(disp) ? iid.ToString(CultureInfo.InvariantCulture) : disp;
                }
            }

            if (_prevCounts == null)
            {
                if (currentTime > 90.0)
                {
                    _prevCounts = curCounts;
                    return confirmed;
                }
                _prevCounts = new Dictionary<int, int>();
            }

            foreach (KeyValuePair<int, int> kv in curCounts)
            {
                int prev = 0;
                _prevCounts.TryGetValue(kv.Key, out prev);
                int delta = kv.Value - prev;
                if (delta > 0)
                {
                    string disp;
                    if (!idToName.TryGetValue(kv.Key, out disp))
                    {
                        disp = kv.Key.ToString(CultureInfo.InvariantCulture);
                    }
                    for (int k = 0; k < delta; k++)
                    {
                        ItemPending p = new ItemPending();
                        p.ItemId = kv.Key;
                        p.DisplayName = disp;
                        p.FirstSeenTime = currentTime;
                        _pending.Add(p);
                    }
                }
            }

            foreach (KeyValuePair<int, int> kv in _prevCounts)
            {
                int cur = 0;
                curCounts.TryGetValue(kv.Key, out cur);
                int drop = kv.Value - cur;
                if (drop > 0)
                {
                    int toCancel = drop;
                    for (int idx = _pending.Count - 1; idx >= 0 && toCancel > 0; idx--)
                    {
                        if (_pending[idx].ItemId == kv.Key)
                        {
                            _pending.RemoveAt(idx);
                            toCancel--;
                        }
                    }
                }
            }

            for (int idx = _pending.Count - 1; idx >= 0; idx--)
            {
                int cur = 0;
                curCounts.TryGetValue(_pending[idx].ItemId, out cur);
                if (cur <= 0) _pending.RemoveAt(idx);
            }

            List<ItemPending> stillPending = new List<ItemPending>();
            for (int i = 0; i < _pending.Count; i++)
            {
                ItemPending entry = _pending[i];
                if ((currentTime - entry.FirstSeenTime) >= _confirmDelaySec)
                {
                    confirmed.Add(BuildEvent(entry, playerName));
                }
                else
                {
                    stillPending.Add(entry);
                }
            }

            _pending.Clear();
            _pending.AddRange(stillPending);
            _prevCounts = curCounts;
            return confirmed;
        }

        public List<Dictionary<string, object>> Flush(string playerName)
        {
            List<Dictionary<string, object>> flushed = new List<Dictionary<string, object>>();
            for (int i = 0; i < _pending.Count; i++)
            {
                flushed.Add(BuildEvent(_pending[i], playerName));
            }
            _pending.Clear();
            return flushed;
        }
    }

    internal sealed class MatchSession
    {
        public string MySummonerName;
        public string ChampionName;
        public string GameMode;
        public string TeamPosition;
        public int CreepScore;
        public double GameStartWallTs;
        public double FinalGameTime;
        public Dictionary<string, object> FullRunes;
        public List<Dictionary<string, object>> ParticipantsSnapshot = new List<Dictionary<string, object>>();
        public readonly List<Dictionary<string, object>> EventsLog = new List<Dictionary<string, object>>();
        public readonly List<Dictionary<string, object>> PausesLog = new List<Dictionary<string, object>>();

        private int _lastRiotEventCount;
        private readonly List<KeyValuePair<double, double>> _hpHistory = new List<KeyValuePair<double, double>>();
        private double _lastTradeEventTime = -999.0;
        private double _lastClutchEventTime = -999.0;
        private bool _hasPrevMana;
        private double _prevMana;
        private double _lastSpellTime = -999.0;
        private double _expectedClockAtStartWall;
        private double _totalPauseSec;
        private bool _inPause;
        private double _pauseStartWall;
        private double _pauseStartGameTime;
        private readonly LiveInventoryTracker _inventory = new LiveInventoryTracker(4.0);

        public void ProcessSample(Dictionary<string, object> data, double nowWallTs)
        {
            Dictionary<string, object> activePlayer = data.ContainsKey("activePlayer") ? data["activePlayer"] as Dictionary<string, object> : null;
            Dictionary<string, object> gameData = data.ContainsKey("gameData") ? data["gameData"] as Dictionary<string, object> : null;
            Dictionary<string, object> eventsObj = data.ContainsKey("events") ? data["events"] as Dictionary<string, object> : null;
            IList riotEvents = Program.AsList(eventsObj, "Events");
            IList allPlayers = Program.AsList(data, "allPlayers");

            double currentTime = Program.GetDouble(gameData, "gameTime", 0.0);
            if (GameStartWallTs <= 0.0 && currentTime >= 0.0)
            {
                GameStartWallTs = nowWallTs - currentTime;
                _expectedClockAtStartWall = GameStartWallTs;
            }
            if (currentTime > FinalGameTime) FinalGameTime = currentTime;

            if (string.IsNullOrEmpty(GameMode) && gameData != null)
            {
                GameMode = Program.GetString(gameData, "gameMode");
            }

            if (activePlayer != null)
            {
                if (string.IsNullOrEmpty(MySummonerName))
                {
                    string rn = Program.GetString(activePlayer, "riotId");
                    string sn = Program.GetString(activePlayer, "summonerName");
                    MySummonerName = !string.IsNullOrEmpty(rn) ? rn : sn;
                }
                if (FullRunes == null && activePlayer.ContainsKey("fullRunes"))
                {
                    FullRunes = activePlayer["fullRunes"] as Dictionary<string, object>;
                }
            }

            Dictionary<string, object> meEntry = Program.FindActivePlayerEntry(allPlayers, activePlayer, MySummonerName);
            if (meEntry != null)
            {
                if (string.IsNullOrEmpty(ChampionName))
                {
                    ChampionName = Program.GetString(meEntry, "championName");
                }
                if (string.IsNullOrEmpty(TeamPosition))
                {
                    string rawPos = Program.GetString(meEntry, "position").Trim().ToUpperInvariant();
                    if (rawPos == "TOP" || rawPos == "JUNGLE" || rawPos == "MIDDLE" || rawPos == "BOTTOM" || rawPos == "UTILITY")
                    {
                        TeamPosition = rawPos;
                    }
                }
                Dictionary<string, object> meScores = meEntry.ContainsKey("scores") ? meEntry["scores"] as Dictionary<string, object> : null;
                if (meScores != null)
                {
                    int csVal = Program.GetInt(meScores, "creepScore", 0);
                    if (csVal > CreepScore) CreepScore = csVal;
                }
            }

            if (allPlayers != null && allPlayers.Count > 0)
            {
                List<Dictionary<string, object>> snap = new List<Dictionary<string, object>>();
                int cap = Math.Min(allPlayers.Count, 10);
                for (int i = 0; i < cap; i++)
                {
                    Dictionary<string, object> pl = allPlayers[i] as Dictionary<string, object>;
                    if (pl == null) continue;
                    Dictionary<string, object> pScores = pl.ContainsKey("scores") ? pl["scores"] as Dictionary<string, object> : null;
                    Dictionary<string, object> rec = new Dictionary<string, object>();
                    rec["summonerName"] = Program.GetString(pl, "summonerName");
                    rec["riotId"] = Program.GetString(pl, "riotId");
                    rec["championName"] = Program.GetString(pl, "championName");
                    rec["team"] = Program.GetString(pl, "team").Trim().ToUpperInvariant();
                    rec["position"] = Program.GetString(pl, "position").Trim().ToUpperInvariant();
                    rec["kills"] = pScores != null ? Program.GetInt(pScores, "kills", 0) : 0;
                    rec["deaths"] = pScores != null ? Program.GetInt(pScores, "deaths", 0) : 0;
                    rec["assists"] = pScores != null ? Program.GetInt(pScores, "assists", 0) : 0;
                    rec["creepScore"] = pScores != null ? Program.GetInt(pScores, "creepScore", 0) : 0;
                    snap.Add(rec);
                }
                if (snap.Count > 0) ParticipantsSnapshot = snap;
            }

            // Détection de pause (utile en partie perso / tournoi)
            if (_expectedClockAtStartWall > 0.0 && currentTime >= 5.0)
            {
                double expectedWall = _expectedClockAtStartWall + currentTime + _totalPauseSec;
                double drift = nowWallTs - expectedWall;
                if (!_inPause && drift >= 4.0)
                {
                    _inPause = true;
                    _pauseStartWall = expectedWall;
                    _pauseStartGameTime = currentTime;
                }
                else if (_inPause && drift < 1.5)
                {
                    double pauseDur = Math.Max(0.0, (nowWallTs - _pauseStartWall));
                    if (pauseDur >= 3.0)
                    {
                        Dictionary<string, object> pRec = new Dictionary<string, object>();
                        pRec["stream_start"] = Math.Round(_pauseStartWall - GameStartWallTs, 1);
                        pRec["stream_end"] = Math.Round(nowWallTs - GameStartWallTs, 1);
                        pRec["duration"] = Math.Round(pauseDur, 1);
                        pRec["in_game_time"] = Math.Round(_pauseStartGameTime, 1);
                        PausesLog.Add(pRec);
                        _totalPauseSec += pauseDur;
                    }
                    _inPause = false;
                }
            }

            if (riotEvents != null && riotEvents.Count > _lastRiotEventCount)
            {
                for (int i = _lastRiotEventCount; i < riotEvents.Count; i++)
                {
                    Dictionary<string, object> ev = riotEvents[i] as Dictionary<string, object>;
                    if (ev != null) EventsLog.Add(ev);
                }
                _lastRiotEventCount = riotEvents.Count;
            }

            string sName = MySummonerName ?? "";
            Dictionary<string, object> stats = (activePlayer != null && activePlayer.ContainsKey("championStats"))
                ? activePlayer["championStats"] as Dictionary<string, object>
                : null;

            if (!string.IsNullOrEmpty(sName) && stats != null)
            {
                double cHp = Program.GetDouble(stats, "currentHealth", 0.0);
                double mHp = Program.GetDouble(stats, "maxHealth", 0.0);
                if (mHp > 0.0 && currentTime >= 60.0)
                {
                    _hpHistory.Add(new KeyValuePair<double, double>(currentTime, cHp));
                    while (_hpHistory.Count > 0 && (currentTime - _hpHistory[0].Key) > 3.0)
                    {
                        _hpHistory.RemoveAt(0);
                    }
                    if (_hpHistory.Count >= 2)
                    {
                        double peakHp = cHp;
                        for (int i = 0; i < _hpHistory.Count; i++)
                        {
                            if (_hpHistory[i].Value > peakHp) peakHp = _hpHistory[i].Value;
                        }
                        double drop = peakHp - cHp;
                        double dropPct = currentTime <= 840.0 ? 0.12 : 0.25;
                        double threshold = Math.Max(80.0, dropPct * mHp);
                        if (drop >= threshold && (currentTime - _lastTradeEventTime) >= 3.0)
                        {
                            Dictionary<string, object> tEv = new Dictionary<string, object>();
                            tEv["EventID"] = (long)Math.Round(currentTime * 1000.0);
                            tEv["EventName"] = "Trade_HP_Loss";
                            tEv["EventTime"] = Math.Round(currentTime, 2);
                            tEv["PlayerName"] = sName;
                            tEv["CurrentHP"] = Math.Round(cHp, 1);
                            tEv["MaxHP"] = Math.Round(mHp, 1);
                            tEv["DropPct"] = Math.Round(drop / mHp, 3);
                            EventsLog.Add(tEv);
                            _lastTradeEventTime = currentTime;
                            _hpHistory.Clear();
                            _hpHistory.Add(new KeyValuePair<double, double>(currentTime, cHp));
                        }
                    }

                    if (cHp > 1.0 && (cHp / mHp) < 0.25 && (currentTime - _lastClutchEventTime) >= 15.0)
                    {
                        Dictionary<string, object> cEv = new Dictionary<string, object>();
                        cEv["EventID"] = (long)Math.Round(currentTime * 1000.0) + 1;
                        cEv["EventName"] = "Low_HP_Clutch";
                        cEv["EventTime"] = Math.Round(currentTime, 2);
                        cEv["PlayerName"] = sName;
                        EventsLog.Add(cEv);
                        _lastClutchEventTime = currentTime;
                    }
                }

                double cMana = Program.GetDouble(stats, "resourceValue", 0.0);
                double mMana = Program.GetDouble(stats, "resourceMax", 0.0);
                if (mMana > 0.0)
                {
                    if (!_hasPrevMana)
                    {
                        _prevMana = cMana;
                        _hasPrevMana = true;
                    }
                    else
                    {
                        if ((_prevMana - cMana) >= 5.0 && (currentTime - _lastSpellTime) >= 0.45)
                        {
                            Dictionary<string, object> sEv = new Dictionary<string, object>();
                            sEv["EventID"] = (long)Math.Round(currentTime * 1000.0) + 2;
                            sEv["EventName"] = "Spell_Cast";
                            sEv["EventTime"] = Math.Round(currentTime, 2);
                            sEv["PlayerName"] = sName;
                            EventsLog.Add(sEv);
                            _lastSpellTime = currentTime;
                        }
                        _prevMana = cMana;
                    }
                }
            }

            if (meEntry != null)
            {
                IList items = Program.AsList(meEntry, "items");
                List<Dictionary<string, object>> bought = _inventory.Update(items, currentTime, sName);
                for (int i = 0; i < bought.Count; i++) EventsLog.Add(bought[i]);
            }
        }

        public Dictionary<string, object> FinalizeAndBuildPayload(double endWallTs)
        {
            List<Dictionary<string, object>> flushed = _inventory.Flush(MySummonerName ?? "");
            for (int i = 0; i < flushed.Count; i++) EventsLog.Add(flushed[i]);

            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["schema_version"] = 2;
            payload["source"] = "open_live_tracker";
            payload["my_summoner_name"] = MySummonerName ?? "";
            payload["champion"] = ChampionName ?? "";
            payload["team_position"] = TeamPosition ?? "";
            payload["cs"] = CreepScore;
            payload["game_mode"] = GameMode ?? "";
            payload["game_start_ts"] = Math.Round(GameStartWallTs, 3);
            payload["game_end_ts"] = Math.Round(endWallTs, 3);
            payload["final_game_time"] = Math.Round(FinalGameTime, 2);
            if (FullRunes != null) payload["runes"] = FullRunes;
            if (ParticipantsSnapshot != null && ParticipantsSnapshot.Count > 0) payload["participants"] = ParticipantsSnapshot;
            payload["pauses"] = PausesLog;
            payload["events"] = EventsLog;
            return payload;
        }
    }

    internal sealed class ConfigForm : Form
    {
        private readonly TextBox _txtUrl;
        private readonly TextBox _txtToken;
        private readonly CheckBox _chkAuto;
        public TrackerConfig ResultConfig { get; private set; }

        public ConfigForm(TrackerConfig current)
        {
            Text = "Scrubby Live Tracker — Configuration";
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Width = 460;
            Height = 250;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            Label lblUrl = new Label();
            lblUrl.Text = "URL du serveur Scrubby :";
            lblUrl.Left = 16;
            lblUrl.Top = 16;
            lblUrl.Width = 410;

            _txtUrl = new TextBox();
            _txtUrl.Left = 16;
            _txtUrl.Top = 36;
            _txtUrl.Width = 410;
            _txtUrl.Text = current.server_url ?? "https://scrubby.fr";

            Label lblTok = new Label();
            lblTok.Text = "Token personnel Scrubby (Paramètres du site) :";
            lblTok.Left = 16;
            lblTok.Top = 68;
            lblTok.Width = 410;

            _txtToken = new TextBox();
            _txtToken.Left = 16;
            _txtToken.Top = 88;
            _txtToken.Width = 410;
            _txtToken.Text = current.tracker_token ?? "";

            _chkAuto = new CheckBox();
            _chkAuto.Text = "Envoyer automatiquement le résumé JSON en fin de partie";
            _chkAuto.Left = 16;
            _chkAuto.Top = 122;
            _chkAuto.Width = 410;
            _chkAuto.Checked = current.auto_upload;

            Button btnSave = new Button();
            btnSave.Text = "Enregistrer";
            btnSave.Left = 246;
            btnSave.Top = 162;
            btnSave.Width = 90;
            btnSave.Click += delegate
            {
                TrackerConfig cfg = new TrackerConfig();
                cfg.server_url = (_txtUrl.Text ?? "").Trim().TrimEnd('/');
                cfg.tracker_token = (_txtToken.Text ?? "").Trim();
                cfg.auto_upload = _chkAuto.Checked;
                ResultConfig = cfg;
                DialogResult = DialogResult.OK;
                Close();
            };

            Button btnCancel = new Button();
            btnCancel.Text = "Annuler";
            btnCancel.Left = 344;
            btnCancel.Top = 162;
            btnCancel.Width = 82;
            btnCancel.Click += delegate
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };

            Controls.Add(lblUrl);
            Controls.Add(_txtUrl);
            Controls.Add(lblTok);
            Controls.Add(_txtToken);
            Controls.Add(_chkAuto);
            Controls.Add(btnSave);
            Controls.Add(btnCancel);
            AcceptButton = btnSave;
            CancelButton = btnCancel;
        }
    }

    internal static class Program
    {
        private const string LiveClientUrl = "https://127.0.0.1:2999/liveclientdata/allgamedata";
        private const string StartupRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupValueName = "LoLLiveTracker";
        private const int MaxLocalMatches = 50;

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        private static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly string ConfigPath = Path.Combine(BaseDir, "config.json");
        private static readonly string MatchesDir = Path.Combine(BaseDir, "matches");

        private static NotifyIcon _tray;
        private static ToolStripMenuItem _statusItem;
        private static ToolStripMenuItem _startupItem;
        private static Icon _iconIdle;
        private static Icon _iconActive;
        private static Icon _iconOk;
        private static Icon _iconWarn;
        private static volatile bool _running = true;
        private static TrackerConfig _config;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        private static void ConfigureTls()
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls12;
            // Accepter le certificat auto-signé UNIQUEMENT pour l'API locale Riot sur 127.0.0.1:2999
            ServicePointManager.ServerCertificateValidationCallback = delegate(object sender, X509Certificate cert, X509Chain chain, SslPolicyErrors errors)
            {
                HttpWebRequest req = sender as HttpWebRequest;
                if (req != null && req.RequestUri != null && req.RequestUri.Host == "127.0.0.1" && req.RequestUri.Port == 2999)
                {
                    return true;
                }
                return errors == SslPolicyErrors.None;
            };
        }

        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null && args.Length > 0)
            {
                if (string.Equals(args[0], "--selftest", StringComparison.OrdinalIgnoreCase))
                {
                    return RunSelfTest();
                }
                if (string.Equals(args[0], "--probe", StringComparison.OrdinalIgnoreCase))
                {
                    return RunLiveProbe();
                }
            }

            bool createdNew = false;
            using (Mutex single = new Mutex(true, "LoLOpenLiveTracker_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    return 0;
                }

                ConfigureTls();

                _config = LoadConfig();
                Directory.CreateDirectory(MatchesDir);
                PruneOldMatches();

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                _iconIdle = CreateTrayIcon(Color.Transparent);
                _iconActive = CreateTrayIcon(Color.FromArgb(34, 197, 94));
                _iconOk = CreateTrayIcon(Color.FromArgb(56, 189, 248));
                _iconWarn = CreateTrayIcon(Color.FromArgb(245, 158, 11));

                ContextMenuStrip menu = new ContextMenuStrip();
                _statusItem = new ToolStripMenuItem("Statut : En attente de LoL...");
                _statusItem.Enabled = false;
                menu.Items.Add(_statusItem);
                menu.Items.Add(new ToolStripSeparator());

                ToolStripMenuItem cfgItem = new ToolStripMenuItem("Configurer serveur && token...");
                cfgItem.Click += delegate { OpenConfigDialog(); };
                menu.Items.Add(cfgItem);

                ToolStripMenuItem pingItem = new ToolStripMenuItem("Tester la connexion serveur");
                pingItem.Click += delegate { TestPing(true); };
                menu.Items.Add(pingItem);

                ToolStripMenuItem folderItem = new ToolStripMenuItem("Ouvrir le dossier matches/ (JSON)");
                folderItem.Click += delegate
                {
                    Directory.CreateDirectory(MatchesDir);
                    System.Diagnostics.Process.Start("explorer.exe", MatchesDir);
                };
                menu.Items.Add(folderItem);

                _startupItem = new ToolStripMenuItem("Lancer au démarrage de Windows");
                _startupItem.Checked = IsStartupEnabled();
                _startupItem.Click += delegate { ToggleStartup(); };
                menu.Items.Add(_startupItem);

                menu.Items.Add(new ToolStripSeparator());
                ToolStripMenuItem uninstallItem = new ToolStripMenuItem("Désinstaller proprement...");
                uninstallItem.Click += delegate { UninstallApp(); };
                menu.Items.Add(uninstallItem);

                ToolStripMenuItem quitItem = new ToolStripMenuItem("Quitter");
                quitItem.Click += delegate
                {
                    _running = false;
                    _tray.Visible = false;
                    Application.ExitThread();
                };
                menu.Items.Add(quitItem);

                _tray = new NotifyIcon();
                _tray.Icon = _iconIdle;
                _tray.Text = "Scrubby Live Tracker — En attente de partie";
                _tray.ContextMenuStrip = menu;
                _tray.Visible = true;
                _tray.DoubleClick += delegate { OpenConfigDialog(); };

                Thread worker = new Thread(PollLoop);
                worker.IsBackground = true;
                worker.Start();

                Application.Run();
                return 0;
            }
        }

        private static void PollLoop()
        {
            MatchSession activeSession = null;
            bool wasInGame = false;

            while (_running)
            {
                bool gotSample = false;
                try
                {
                    string raw = HttpGet(LiveClientUrl, null, 1200);
                    if (!string.IsNullOrEmpty(raw))
                    {
                        Dictionary<string, object> data = Json.Deserialize<Dictionary<string, object>>(raw);
                        if (data != null)
                        {
                            Dictionary<string, object> evObj = data.ContainsKey("events") ? data["events"] as Dictionary<string, object> : null;
                            IList evArr = AsList(evObj, "Events");
                            if (evArr != null && evArr.Count > 0)
                            {
                                if (activeSession == null) activeSession = new MatchSession();
                                double nowWall = GetUnixTimeSeconds();
                                activeSession.ProcessSample(data, nowWall);
                                wasInGame = true;
                                gotSample = true;

                                string ch = string.IsNullOrEmpty(activeSession.ChampionName) ? "LoL" : activeSession.ChampionName;
                                int mm = (int)(activeSession.FinalGameTime / 60.0);
                                int ss = (int)(activeSession.FinalGameTime % 60.0);
                                string statusTxt = string.Format(CultureInfo.InvariantCulture, "En game : {0} ({1:00}:{2:00})", ch, mm, ss);
                                UpdateTrayState(_iconActive, "Scrubby Live Tracker — " + statusTxt, statusTxt);
                            }
                        }
                    }
                }
                catch
                {
                    gotSample = false;
                }

                if (!gotSample && wasInGame && activeSession != null)
                {
                    double endWall = GetUnixTimeSeconds();
                    if (activeSession.FinalGameTime >= 60.0 && activeSession.EventsLog.Count > 0)
                    {
                        SaveAndUploadMatch(activeSession, endWall);
                    }
                    activeSession = null;
                    wasInGame = false;
                    UpdateTrayState(_iconIdle, "Scrubby Live Tracker — En attente de partie", "Statut : En attente de LoL...");
                }

                Thread.Sleep(wasInGame ? 500 : 3000);
            }
        }

        private static void SaveAndUploadMatch(MatchSession session, double endWall)
        {
            try
            {
                Dictionary<string, object> payload = session.FinalizeAndBuildPayload(endWall);
                string champSafe = SanitizeFilename(string.IsNullOrEmpty(session.ChampionName) ? "Match" : session.ChampionName);
                string fileName = string.Format(CultureInfo.InvariantCulture, "match_{0}_{1}.json", DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture), champSafe);
                string fullPath = Path.Combine(MatchesDir, fileName);
                string jsonStr = Json.Serialize(payload);
                File.WriteAllText(fullPath, jsonStr, new UTF8Encoding(false));
                PruneOldMatches();

                TrackerConfig cfg = _config;
                if (cfg != null && cfg.auto_upload && !string.IsNullOrEmpty(cfg.server_url) && !string.IsNullOrEmpty(cfg.tracker_token))
                {
                    string ingestUrl = cfg.server_url.TrimEnd('/') + "/api/tracker/ingest";
                    bool sent = false;
                    for (int attempt = 1; attempt <= 3 && !sent; attempt++)
                    {
                        try
                        {
                            Dictionary<string, string> headers = new Dictionary<string, string>();
                            headers["X-Tracker-Token"] = cfg.tracker_token;
                            HttpPostJson(ingestUrl, jsonStr, headers, 8000);
                            sent = true;
                        }
                        catch
                        {
                            if (attempt < 3) Thread.Sleep(1500 * attempt);
                        }
                    }

                    if (sent)
                    {
                        UpdateTrayState(_iconOk, "Scrubby Live Tracker — Match envoyé !", "Dernier match envoyé : " + champSafe);
                    }
                    else
                    {
                        UpdateTrayState(_iconWarn, "Scrubby Live Tracker — Sauvé localement", "Sauvé en local (envoi serveur échoué)");
                    }
                }
                else
                {
                    UpdateTrayState(_iconOk, "Scrubby Live Tracker — Sauvé localement", "Sauvé localement : " + fileName);
                }
            }
            catch
            {
                UpdateTrayState(_iconWarn, "Scrubby Live Tracker — Erreur sauvegarde", "Erreur lors de la sauvegarde locale");
            }
        }

        private static void PruneOldMatches()
        {
            try
            {
                if (!Directory.Exists(MatchesDir)) return;
                string[] files = Directory.GetFiles(MatchesDir, "match_*.json");
                if (files.Length <= MaxLocalMatches) return;
                Array.Sort(files, delegate(string a, string b)
                {
                    return File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a));
                });
                for (int i = MaxLocalMatches; i < files.Length; i++)
                {
                    try { File.Delete(files[i]); }
                    catch { }
                }
            }
            catch { }
        }

        private static void OpenConfigDialog()
        {
            if (_tray == null) return;
            using (ConfigForm form = new ConfigForm(_config ?? new TrackerConfig()))
            {
                if (form.ShowDialog() == DialogResult.OK && form.ResultConfig != null)
                {
                    _config = form.ResultConfig;
                    SaveConfig(_config);
                    TestPing(true);
                }
            }
        }

        private static void TestPing(bool showDialog)
        {
            TrackerConfig cfg = _config ?? new TrackerConfig();
            if (string.IsNullOrEmpty(cfg.server_url) || string.IsNullOrEmpty(cfg.tracker_token))
            {
                if (showDialog)
                {
                    MessageBox.Show("Renseigne d'abord l'URL Scrubby et ton token personnel.", "Scrubby Live Tracker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return;
            }
            try
            {
                Dictionary<string, string> headers = new Dictionary<string, string>();
                headers["X-Tracker-Token"] = cfg.tracker_token;
                string raw = HttpGet(cfg.server_url.TrimEnd('/') + "/api/tracker/ping", headers, 5000);
                Dictionary<string, object> res = Json.Deserialize<Dictionary<string, object>>(raw);
                string uname = res != null ? GetString(res, "username") : "";
                if (showDialog)
                {
                    MessageBox.Show("Connexion Scrubby OK !\nCompte connecté : " + uname, "Scrubby Live Tracker", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                if (showDialog)
                {
                    MessageBox.Show("Échec de connexion à Scrubby :\n" + ex.Message, "Scrubby Live Tracker", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private static TrackerConfig LoadConfig()
        {
            TrackerConfig cfg = new TrackerConfig();
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string txt = File.ReadAllText(ConfigPath, Encoding.UTF8);
                    TrackerConfig parsed = Json.Deserialize<TrackerConfig>(txt);
                    if (parsed != null) cfg = parsed;
                }
            }
            catch { }
            if (string.IsNullOrEmpty(cfg.server_url)) cfg.server_url = "https://scrubby.fr";
            return cfg;
        }

        private static void SaveConfig(TrackerConfig cfg)
        {
            try
            {
                File.WriteAllText(ConfigPath, Json.Serialize(cfg), Encoding.UTF8);
            }
            catch { }
        }

        private static void UninstallApp()
        {
            DialogResult res = MessageBox.Show(
                "Veux-tu désinstaller Scrubby Live Tracker ?\n\n"
                + "Cela va supprimer proprement :\n"
                + "• Le lancement automatique au démarrage de Windows\n"
                + "• config.json, LISEZMOI.txt et le dossier matches/\n"
                + "• LoLLiveTracker.exe (et son dossier s'il est vide)\n\n"
                + "Aucun autre fichier de ton PC ne sera touché.",
                "Désinstaller Scrubby Live Tracker",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2
            );
            if (res != DialogResult.Yes) return;

            try
            {
                // 1) Retirer la clé de démarrage Windows
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupRegKey, true))
                {
                    if (key != null) key.DeleteValue(StartupValueName, false);
                }
            }
            catch { }

            try
            {
                // 2) Supprimer uniquement nos fichiers connus (config.json, LISEZMOI.txt, matches/)
                if (File.Exists(ConfigPath)) File.Delete(ConfigPath);
            }
            catch { }
            try
            {
                string readmePath = Path.Combine(BaseDir, "LISEZMOI.txt");
                if (File.Exists(readmePath)) File.Delete(readmePath);
            }
            catch { }
            try
            {
                if (Directory.Exists(MatchesDir)) Directory.Delete(MatchesDir, true);
            }
            catch { }

            // 3) Fermer l'app puis supprimer l'exécutable (et le dossier parent uniquement s'il est vide)
            try
            {
                string exePath = Application.ExecutablePath;
                string dirPath = BaseDir.TrimEnd('\\', '/');
                string cmdArgs = string.Format(
                    CultureInfo.InvariantCulture,
                    "/c ping 127.0.0.1 -n 3 > nul & del /f /q \"{0}\" & rmdir \"{1}\" 2>nul",
                    exePath.Replace("\"", ""),
                    dirPath.Replace("\"", "")
                );
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", cmdArgs);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden;
                psi.WorkingDirectory = Path.GetTempPath();
                System.Diagnostics.Process.Start(psi);
            }
            catch { }

            _running = false;
            if (_tray != null) _tray.Visible = false;
            Application.ExitThread();
        }

        private static bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupRegKey, false))
                {
                    return key != null && key.GetValue(StartupValueName) != null;
                }
            }
            catch { return false; }
        }

        private static void ToggleStartup()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupRegKey, true))
                {
                    if (key == null) return;
                    if (IsStartupEnabled())
                    {
                        key.DeleteValue(StartupValueName, false);
                        _startupItem.Checked = false;
                    }
                    else
                    {
                        key.SetValue(StartupValueName, "\"" + Application.ExecutablePath + "\"");
                        _startupItem.Checked = true;
                    }
                }
            }
            catch { }
        }

        private static void UpdateTrayState(Icon icon, string tooltip, string menuStatus)
        {
            if (_tray == null) return;
            try
            {
                Control inv = _tray.ContextMenuStrip;
                if (inv != null && inv.IsHandleCreated && inv.InvokeRequired)
                {
                    inv.BeginInvoke((MethodInvoker)delegate
                    {
                        _tray.Icon = icon;
                        _tray.Text = tooltip.Length > 63 ? tooltip.Substring(0, 63) : tooltip;
                        if (_statusItem != null) _statusItem.Text = menuStatus;
                    });
                }
                else
                {
                    _tray.Icon = icon;
                    _tray.Text = tooltip.Length > 63 ? tooltip.Substring(0, 63) : tooltip;
                    if (_statusItem != null) _statusItem.Text = menuStatus;
                }
            }
            catch { }
        }

        private static Icon CreateTrayIcon(Color statusDot)
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(Color.Transparent);

                bool drewBase = false;
                try
                {
                    using (Icon exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath))
                    {
                        if (exeIcon != null)
                        {
                            using (Bitmap srcBmp = exeIcon.ToBitmap())
                            {
                                g.DrawImage(srcBmp, new Rectangle(0, 0, 32, 32));
                                drewBase = true;
                            }
                        }
                    }
                }
                catch { drewBase = false; }

                if (!drewBase)
                {
                    using (SolidBrush bg = new SolidBrush(Color.FromArgb(15, 23, 42)))
                    {
                        g.FillEllipse(bg, 2, 2, 28, 28);
                    }
                    using (SolidBrush dot = new SolidBrush(statusDot.A > 0 ? statusDot : Color.FromArgb(56, 189, 248)))
                    {
                        g.FillEllipse(dot, 7, 7, 18, 18);
                    }
                }
                else if (statusDot.A > 0)
                {
                    // Petit point de statut en bas à droite (vert = en game, bleu = envoyé, orange = alerte)
                    using (SolidBrush rim = new SolidBrush(Color.FromArgb(255, 15, 23, 42)))
                    {
                        g.FillEllipse(rim, 18, 18, 14, 14);
                    }
                    using (SolidBrush dot = new SolidBrush(statusDot))
                    {
                        g.FillEllipse(dot, 20, 20, 10, 10);
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (Icon tmp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)tmp.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        private static string HttpGet(string url, Dictionary<string, string> headers, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.Proxy = null;
            if (headers != null)
            {
                foreach (KeyValuePair<string, string> kv in headers) req.Headers[kv.Key] = kv.Value;
            }
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream st = resp.GetResponseStream())
            using (StreamReader sr = new StreamReader(st, Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        private static string HttpPostJson(string url, string jsonBody, Dictionary<string, string> headers, int timeoutMs)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(jsonBody);
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json; charset=utf-8";
            req.ContentLength = bytes.Length;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.Proxy = null;
            if (headers != null)
            {
                foreach (KeyValuePair<string, string> kv in headers) req.Headers[kv.Key] = kv.Value;
            }
            using (Stream reqStream = req.GetRequestStream())
            {
                reqStream.Write(bytes, 0, bytes.Length);
            }
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream st = resp.GetResponseStream())
            using (StreamReader sr = new StreamReader(st, Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        internal static IList AsList(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return null;
            return dict[key] as IList;
        }

        internal static Dictionary<string, object> FindActivePlayerEntry(IList allPlayers, Dictionary<string, object> activePlayer, string mySummonerName)
        {
            if (allPlayers == null) return null;
            List<string> candidates = new List<string>();
            if (activePlayer != null)
            {
                AddCandidate(candidates, GetString(activePlayer, "riotId"));
                AddCandidate(candidates, GetString(activePlayer, "summonerName"));
                AddCandidate(candidates, GetString(activePlayer, "riotIdGameName"));
            }
            AddCandidate(candidates, mySummonerName);
            if (candidates.Count == 0) return null;

            for (int i = 0; i < allPlayers.Count; i++)
            {
                Dictionary<string, object> p = allPlayers[i] as Dictionary<string, object>;
                if (p == null) continue;
                string[] vals = { GetString(p, "riotId").ToLowerInvariant(), GetString(p, "summonerName").ToLowerInvariant(), GetString(p, "riotIdGameName").ToLowerInvariant() };
                for (int v = 0; v < vals.Length; v++)
                {
                    if (!string.IsNullOrEmpty(vals[v]) && candidates.Contains(vals[v])) return p;
                }
            }
            for (int i = 0; i < allPlayers.Count; i++)
            {
                Dictionary<string, object> p = allPlayers[i] as Dictionary<string, object>;
                if (p == null) continue;
                string pn = GetString(p, "summonerName").ToLowerInvariant();
                if (string.IsNullOrEmpty(pn)) pn = GetString(p, "riotId").ToLowerInvariant();
                if (string.IsNullOrEmpty(pn)) continue;
                for (int c = 0; c < candidates.Count; c++)
                {
                    if (pn.Contains(candidates[c]) || candidates[c].Contains(pn)) return p;
                }
            }
            return null;
        }

        private static void AddCandidate(List<string> list, string raw)
        {
            if (string.IsNullOrEmpty(raw)) return;
            string s = raw.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(s) && !list.Contains(s)) list.Add(s);
        }

        internal static string GetString(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return "";
            return Convert.ToString(dict[key], CultureInfo.InvariantCulture) ?? "";
        }

        internal static int GetInt(Dictionary<string, object> dict, string key, int fallback)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return fallback;
            try { return Convert.ToInt32(dict[key], CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }

        internal static double GetDouble(Dictionary<string, object> dict, string key, double fallback)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return fallback;
            try { return Convert.ToDouble(dict[key], CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }

        private static double GetUnixTimeSeconds()
        {
            DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            return (DateTime.UtcNow - epoch).TotalSeconds;
        }

        private static string SanitizeFilename(string name)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-') sb.Append(c);
            }
            return sb.Length > 0 ? sb.ToString() : "Match";
        }

        private static int RunLiveProbe()
        {
            ConfigureTls();
            try
            {
                string raw = HttpGet(LiveClientUrl, null, 2000);
                if (string.IsNullOrEmpty(raw))
                {
                    Console.WriteLine("LIVE_PROBE_IDLE");
                    return 2;
                }
                Dictionary<string, object> data = Json.Deserialize<Dictionary<string, object>>(raw);
                Dictionary<string, object> evObj = data != null && data.ContainsKey("events") ? data["events"] as Dictionary<string, object> : null;
                IList evArr = AsList(evObj, "Events");
                if (data == null || evArr == null || evArr.Count == 0)
                {
                    Console.WriteLine("LIVE_PROBE_IDLE");
                    return 2;
                }
                MatchSession s = new MatchSession();
                s.ProcessSample(data, GetUnixTimeSeconds());
                Console.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "LIVE_PROBE_OK champ={0} player={1} time={2:0.0}s events={3}",
                    string.IsNullOrEmpty(s.ChampionName) ? "?" : s.ChampionName,
                    string.IsNullOrEmpty(s.MySummonerName) ? "?" : s.MySummonerName,
                    s.FinalGameTime,
                    s.EventsLog.Count
                ));
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("LIVE_PROBE_IDLE err=" + ex.Message);
                return 2;
            }
        }

        private static Dictionary<string, object> RoundTripJson(Dictionary<string, object> sample)
        {
            return Json.Deserialize<Dictionary<string, object>>(Json.Serialize(sample));
        }

        private static int RunSelfTest()
        {
            MatchSession s = new MatchSession();
            Dictionary<string, object> ev0 = new Dictionary<string, object> { { "EventName", "GameStart" }, { "EventTime", 0.0 } };

            // Frame 1 : t=70s, 1000/1000 HP, 500 mana, no items (round-trippé en JSON pour tester ArrayList)
            Dictionary<string, object> s1 = RoundTripJson(MakeSample(70.0, 1000.0, 1000.0, 500.0, 500.0, new object[] { ev0 }, new object[0]));
            s.ProcessSample(s1, 1070.0);

            // Frame 2 : t=71s, 800/1000 HP (-20% -> Trade_HP_Loss), 420 mana (-80 -> Spell_Cast), item 3070
            Dictionary<string, object> it1 = new Dictionary<string, object> { { "itemID", 3070 }, { "displayName", "Tear" } };
            Dictionary<string, object> s2 = RoundTripJson(MakeSample(71.0, 800.0, 1000.0, 420.0, 500.0, new object[] { ev0 }, new object[] { it1 }));
            s.ProcessSample(s2, 1071.0);

            // Frame 3 : t=76s, item 3070 confirmed (>4s)
            Dictionary<string, object> s3 = RoundTripJson(MakeSample(76.0, 820.0, 1000.0, 420.0, 500.0, new object[] { ev0 }, new object[] { it1 }));
            s.ProcessSample(s3, 1076.0);

            Dictionary<string, object> payload = s.FinalizeAndBuildPayload(1076.0);
            List<Dictionary<string, object>> evs = payload["events"] as List<Dictionary<string, object>>;
            bool hasTrade = false, hasSpell = false, hasItem = false;
            for (int i = 0; i < evs.Count; i++)
            {
                string nm = GetString(evs[i], "EventName");
                if (nm == "Trade_HP_Loss") hasTrade = true;
                if (nm == "Spell_Cast") hasSpell = true;
                if (nm == "Item_Purchased") hasItem = true;
            }
            string serialized = Json.Serialize(payload);
            if (!hasTrade || !hasSpell || !hasItem || string.IsNullOrEmpty(serialized) || string.IsNullOrEmpty(s.ChampionName) || s.TeamPosition != "UTILITY" || s.CreepScore != 24 || s.ParticipantsSnapshot.Count != 1)
            {
                Console.Error.WriteLine("SELFTEST_FAILED");
                return 1;
            }
            Console.WriteLine("SELFTEST_OK champ=" + s.ChampionName + " pos=" + s.TeamPosition + " cs=" + s.CreepScore + " events=" + evs.Count + " json_bytes=" + serialized.Length);
            return 0;
        }

        private static Dictionary<string, object> MakeSample(double gt, double hp, double maxHp, double mana, double maxMana, object[] riotEvs, object[] items)
        {
            Dictionary<string, object> stats = new Dictionary<string, object>
            {
                { "currentHealth", hp }, { "maxHealth", maxHp },
                { "resourceValue", mana }, { "resourceMax", maxMana }
            };
            Dictionary<string, object> ap = new Dictionary<string, object>
            {
                { "riotId", "TestPlayer#EUW" }, { "summonerName", "TestPlayer" }, { "championStats", stats }
            };
            Dictionary<string, object> me = new Dictionary<string, object>
            {
                { "riotId", "TestPlayer#EUW" }, { "summonerName", "TestPlayer" },
                { "championName", "Alistar" }, { "team", "ORDER" }, { "position", "UTILITY" },
                { "scores", new Dictionary<string, object> { { "kills", 1 }, { "deaths", 0 }, { "assists", 4 }, { "creepScore", 24 } } },
                { "items", items }
            };
            return new Dictionary<string, object>
            {
                { "gameData", new Dictionary<string, object> { { "gameTime", gt }, { "gameMode", "CLASSIC" } } },
                { "events", new Dictionary<string, object> { { "Events", riotEvs } } },
                { "activePlayer", ap },
                { "allPlayers", new object[] { me } }
            };
        }
    }
}
