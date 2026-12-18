using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;

[assembly: AssemblyTitle("Lumi · 游戏图片超分")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Lumi.Tests")]
namespace Lumi
{
    public sealed class LumiPlugin : GenericPlugin
    {
        public override Guid Id { get { return new Guid("192829cc-ab21-47e9-b67f-d742d5fdb1a7"); } }
        internal static readonly string Root = Path.GetDirectoryName(typeof(LumiPlugin).Assembly.Location);
        private Studio current;
        public LumiPlugin(IPlayniteAPI api) : base(api) { Properties = new GenericPluginProperties { HasSettings = false }; }
        public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
        {
            if (args.Games != null && args.Games.Count > 0)
                yield return new GameMenuItem { Description = "映晰 · 游戏图片超分…", Icon = Path.Combine(Root, "icon.png"), Action = a => Open(a.Games) };
        }
        public override IEnumerable<MainMenuItem> GetMainMenuItems(GetMainMenuItemsArgs args)
        {
            yield return new MainMenuItem { Description = "映晰 · 游戏图片超分…", Icon = Path.Combine(Root, "icon.png"), Action = a => Open(PlayniteApi.MainView.SelectedGames) };
        }
        private void Open(IEnumerable<Game> selected)
        {
            try
            {
                if (current != null) { current.Activate(); return; }
                var data = GetPluginUserDataPath();
                var store = new GameStore(PlayniteApi.Database);
                current = new Studio(store, data, (selected ?? Enumerable.Empty<Game>()).Select(g => g.Id).Distinct().ToArray());
                var main = Application.Current?.MainWindow;
                if (main != null && main.IsVisible) current.Owner = main;
                current.Closed += (s, e) => current = null;
                current.Show();
            }
            catch (Exception e) { current = null; PlayniteApi.Dialogs.ShowErrorMessage(e.Message, "映晰 · 无法打开"); }
        }
    }

    // Only the UI thread touches the live SDK. Workers receive immutable file snapshots.
    internal interface IStore
    {
        List<Asset> Snapshot(Guid[] selection, bool covers, bool backgrounds);
        Asset Commit(Asset old, string expectedHash, string file, string resultHash, Action beforeUpdate);
    }
    internal sealed class GameStore : IStore
    {
        readonly IGameDatabaseAPI db;
        public GameStore(IGameDatabaseAPI db) { this.db = db; }
        static string Read(Game g, bool cover) => cover ? g.CoverImage : g.BackgroundImage;
        static void Write(Game g, bool cover, string value) { if (cover) g.CoverImage = value; else g.BackgroundImage = value; }
        Asset Make(Game g, bool cover)
        {
            string id = Read(g, cover), path = null;
            if (!string.IsNullOrWhiteSpace(id) && !id.Contains("://") && !id.StartsWith(@"\\"))
            {
                try { path = Path.IsPathRooted(id) ? id : db.GetFullFilePath(id); } catch (ArgumentException) { }
            }
            return new Asset(g.Id, g.Name, cover, id, path);
        }
        public List<Asset> Snapshot(Guid[] selection, bool covers, bool backgrounds)
        {
            var result = new List<Asset>();
            IEnumerable<Game> games = selection == null ? db.Games.AsEnumerable().OrderBy(g => g.Name).AsEnumerable() : selection.Select(id => db.Games.Get(id));
            foreach (var g in games.Where(g => g != null))
            {
                if (covers) result.Add(Make(g, true));
                if (backgrounds) result.Add(Make(g, false));
            }
            return result;
        }
        public Asset Commit(Asset old, string expectedHash, string file, string resultHash, Action beforeUpdate)
        {
            var g = db.Games.Get(old.GameId);
            if (g == null || Read(g, old.Cover) != old.Reference || !string.Equals(Make(g, old.Cover).Path, old.Path, StringComparison.OrdinalIgnoreCase) || Images.Hash(old.Path) != expectedHash)
                throw new IOException("原图已变动，请刷新后再试。");
            string added = db.AddFile(file, old.GameId);
            if (string.IsNullOrEmpty(added) || added == old.Reference) throw new IOException("Playnite 未能导入图片。");
            bool attempted = false;
            try
            {
                if (Images.Hash(db.GetFullFilePath(added)) != resultHash) throw new IOException("导入文件校验失败。");
                beforeUpdate();
                if (Read(g, old.Cover) != old.Reference || !string.Equals(Make(g, old.Cover).Path, old.Path, StringComparison.OrdinalIgnoreCase) || Images.Hash(old.Path) != expectedHash) throw new IOException("图片已被其他程序更换。");
                attempted = true;
                Write(g, old.Cover, added);
                db.Games.Update(g);
            }
            catch
            {
                if (attempted)
                {
                    Write(g, old.Cover, old.Reference);
                    try { db.Games.Update(g); }
                    catch { throw new IOException("数据库更新及回滚失败，请检查游戏图片与原图备份。"); }
                }
                RemoveUnused(added, old.GameId, resultHash);
                throw;
            }
            RemoveUnused(old.Reference, old.GameId, expectedHash);
            return Make(g, old.Cover);
        }
        // Never remove external or shared files. Cleanup is optional after successful commit.
        void RemoveUnused(string id, Guid owner, string hash)
        {
            try
            {
                Guid name;
                if (Path.GetDirectoryName(id) != owner.ToString() || !Guid.TryParse(Path.GetFileNameWithoutExtension(id), out name)) return;
                var path = db.GetFullFilePath(id);
                Func<string,bool> used = other => !string.IsNullOrEmpty(other) &&
                    (string.Equals(other.Replace('/','\\'), id, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(other.Replace('/','\\'), path, StringComparison.OrdinalIgnoreCase));
                if (db.Games.Any(x => used(x.CoverImage) || used(x.BackgroundImage) || used(x.Icon))) return;
                if (Images.Hash(path) == hash) db.RemoveFile(id);
            }
            catch { /* An unreferenced file is safer than undoing a successful update. */ }
        }
    }
}
