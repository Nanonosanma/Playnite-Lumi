using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.Database;
using Playnite.API;
using Lumi;

class Check
{
    static string root, sample, run, mode;
    static Studio ui;
    static void Assert(bool condition,string test) { if(!condition) throw new Exception("FAILED: "+test); Console.WriteLine("OK: "+test); }
    [STAThread] static int Main(string[] args)
    {
        try
        {
            root=AppDomain.CurrentDomain.BaseDirectory; sample=args[0]; mode=args[1];
            run=Path.Combine(root,"TestData",Guid.NewGuid().ToString("N").Substring(0,9)); Directory.CreateDirectory(run);
            var app=new Application {ShutdownMode=ShutdownMode.OnExplicitShutdown};
            int result=1;
            app.Dispatcher.BeginInvoke(new Action(async ()=>{
                try { await Test(); result=0; }
                catch(Exception e) { Console.WriteLine(e); }
                finally { app.Shutdown(); }
            }));
            app.Run(); return result;
        }catch(Exception e){Console.WriteLine(e);return 1;}
    }
    static void TestDeviceSettings()
    {
        var path=Path.Combine(run,"options.xml");
        File.WriteAllText(path,@"<Lumi model=""0"" noise=""0"" tile=""128"" quality=""95"" scale=""2"" png=""false"" large=""true"" done=""true"" />");
        var o=Options.Read(path); var auto=o.Profile;
        Assert(o.Device==GpuDevice.Auto && o.Device.Argument=="" && o.Profile==new Options().Profile && o.SkipLarge && o.SkipDone,"1.0 preferences use engine auto");
        const string card="AMD Radeon RX 9070 XT";
        var real=GpuDevice.List("[0 Graphics [iGPU]]  queueC=2[1]\r\n[1 "+card+"]  queueC=2[8]\n[1 "+card+"]  queueC=2[8]\n[1 "+card+"] bugsbn1=0\ninvalid gpu device");
        var waifu=GpuDevice.List("[0 "+card+"] queueC=1\n[1 Graphics [iGPU]] queueC=1");
        Assert(real.Length==2 && real[0].Name=="Graphics [iGPU]" && GpuDevice.List("[999999999999 Bad] queueC=1").Length==0,"parse NCNN lines and deduplicate");
        o.Device=GpuDevice.Resolve(card,real); o.Save(path);
        Assert(o.Device.Argument==" -g 1" && o.Profile!=auto,"manual device separates cache and selects GPU 1");
        var saved=Options.Read(path);
        Assert(!saved.Device.Available && GpuDevice.Resolve(saved.Device.Name,waifu).Argument==" -g 0","remap by name after engine change");
        var missing=GpuDevice.Resolve(card,real.Take(1));
        Assert(!missing.Available && !GpuDevice.Resolve(card,real.Concat(waifu)).Available,"missing or ambiguous GPU requires confirmation");
        try { var arg=missing.Argument; throw new Exception("allowed missing device "+arg); } catch(InvalidOperationException) { Assert(true,"no silent fallback"); }
        new Options().Save(path);
    }
    static async Task Test()
    {
        TestDeviceSettings();
        var dir=Path.Combine(run,"library"); Directory.CreateDirectory(dir);
        using(var db=new GameDatabase(dir))
        {
            db.OpenDatabase(); var api=new DatabaseAPI(db);
            var g=new Game(mode=="demo" ? "命运石之门" : "测试游戏 01"); var h=new Game(mode=="demo" ? "Ever17 · 时空轮回" : "测试游戏 02");
            db.Games.Add(g); db.Games.Add(h);
            string[] names={"c2.jpg","bg2.jpg","cover.jpg","art.jpg"};
            g.CoverImage=api.AddFile(Path.Combine(sample,names[0]),g.Id); g.BackgroundImage=api.AddFile(Path.Combine(sample,names[1]),g.Id);
            h.CoverImage=api.AddFile(Path.Combine(sample,names[2]),h.Id); h.BackgroundImage=api.AddFile(Path.Combine(sample,names[3]),h.Id);
            db.Games.Update(g); db.Games.Update(h);
            Assert(!string.IsNullOrEmpty(g.CoverImage) && api.GetFullFilePath(g.CoverImage).StartsWith(dir),"isolated Playnite file import");
            var backend=new GameStore(api); var assets=backend.Snapshot(new[]{g.Id,h.Id},true,true);
            Assert(assets.Count==4 && assets.All(x=>File.Exists(x.Path)),"4 image references");
            var plugin=new LumiPlugin(new PlayniteAPI { Database=api });
            Assert(plugin.GetGameMenuItems(new Playnite.SDK.Plugins.GetGameMenuItemsArgs{Games=new List<Game>{g}}).Count()==1,"Playnite plugin and menu");
            ui=new Studio(backend,run,new[]{g.Id,h.Id});
            ui.WindowStartupLocation=WindowStartupLocation.Manual; ui.Left=-24000; ui.Top=-24000; ui.ShowInTaskbar=false; ui.ShowActivated=false;
            ui.Show(); await Wait(()=>ui.PreviewButton.IsEnabled || ui.Empty.Text.StartsWith("无法"));
            await Task.Delay(330); Console.WriteLine(ui.Empty.Text+" | "+ui.Status.Text);
            Capture(ui.Logo,"logo",4); Capture(ui.Content as FrameworkElement,"main",1);
            if (mode=="smoke") {ui.Close();return;}
            Assert(ui.PreviewButton.IsEnabled,"image load");
            await Wait(()=>ui.ScanButton.IsEnabled);
            Assert(ui.DeviceBox.SelectedItem==GpuDevice.Auto && ui.DeviceBox.Items.Count>1,"real engine adapter discovery and default");
            ui.DeviceBox.IsDropDownOpen=true; await Task.Delay(120);
            Assert(ui.DeviceBox.IsDropDownOpen,"device chooser"); ui.DeviceBox.IsDropDownOpen=false;
            ui.DeviceBox.SelectedIndex=1;
            var chosen=(GpuDevice)ui.DeviceBox.SelectedItem;
            Console.WriteLine("Manual device: "+chosen.Label);
            Click(ui.ScanButton); await Wait(()=>ui.ScanButton.IsEnabled && ui.PreviewButton.IsEnabled);
            Assert(((GpuDevice)ui.DeviceBox.SelectedItem).Name==chosen.Name,"refresh maps unique adapter");
            await TestSession(backend,g,h,api,assets);
            ui.Close();
            if(mode=="preview") return;
            var optionsFile=Path.Combine(run,"options.xml");
            Assert(Options.Read(optionsFile).Device.Name==chosen.Name,"manual device persisted");
            ui=Reopen(backend,g.Id); await Wait(()=>ui.ScanButton.IsEnabled && ui.PreviewButton.IsEnabled);
            Assert(((GpuDevice)ui.DeviceBox.SelectedItem).Name==chosen.Name,"manual choice restored");
            ui.Close();
            new Options { Device=GpuDevice.Parse("[0 Missing Test Device] queueC=1") }.Save(optionsFile);
            ui=Reopen(backend,g.Id); await Wait(()=>ui.ScanButton.IsEnabled && ui.Original.Source!=null);
            Assert(!ui.PreviewButton.IsEnabled && !ui.StartButton.IsEnabled && ui.RestoreButton.IsEnabled && ui.DevicePending.IsVisible,"missing adapter blocks rendering but not restore");
            ui.DeviceBox.SelectedIndex=0; await Wait(()=>ui.PreviewButton.IsEnabled && ui.StartButton.IsEnabled);
            Assert(!ui.DevicePending.IsVisible,"can recover with automatic selection");
            Click(ui.ScanButton); ui.Close(); await Task.Delay(400);
            Assert(Options.Read(optionsFile).Device==GpuDevice.Auto,"closing while scanning preserves choice");
        }
    }
    static Studio Reopen(GameStore store,Guid game)
    {
        var window=new Studio(store,run,new[]{game}) { WindowStartupLocation=WindowStartupLocation.Manual, Left=-24000, Top=-24000, ShowInTaskbar=false, ShowActivated=false };
        window.Show(); return window;
    }
    static void Click(Button b) { Assert(b.IsEnabled && b.Visibility==Visibility.Visible,"action "+b.Name); b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
    static async Task Wait(Func<bool> ready, int timeout=160000)
    {
        var start=DateTime.UtcNow;
        while(!ready()){ await Task.Delay(60); if((DateTime.UtcNow-start).TotalMilliseconds>timeout)throw new TimeoutException(ui.Status.Text+" | "+ui.Empty.Text); }
        await Task.Delay(130);
    }
    static void Capture(FrameworkElement v,string name,int scale)
    {
        ui.UpdateLayout(); int w=(int)v.ActualWidth, h=(int)v.ActualHeight;
        var bmp=new RenderTargetBitmap(w*scale,h*scale,96*scale,96*scale,PixelFormats.Pbgra32);
        var drawing=new DrawingVisual(); using(var c=drawing.RenderOpen()) c.DrawRectangle(new VisualBrush(v){Stretch=Stretch.Fill},null,new Rect(0,0,w,h));
        bmp.Render(drawing); var enc=new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp));
        using(var f=File.Create(Path.Combine(sample,name+".png"))) enc.Save(f);
    }
    static async Task TestSession(GameStore store,Game g,Game h,DatabaseAPI api,List<Asset> assets)
    {
        string cover=g.CoverImage; ui.Queue.SelectedIndex=1; await Wait(()=>ui.PreviewButton.IsEnabled);
        Click(ui.PreviewButton); await Wait(()=>ui.CancelButton.Visibility==Visibility.Collapsed);
        await Task.Delay(520); Console.WriteLine(ui.Status.Text+" | "+ui.PreviewNote.Text);
        Assert(ui.After.Source!=null && g.CoverImage==cover && g.BackgroundImage==assets[1].Reference,"non-destructive preview");
        Capture(ui.Content as FrameworkElement,"compare-bg",1);
        ui.DeviceBox.SelectedIndex=0;
        await Wait(()=>ui.PreviewButton.IsEnabled && ui.After.Source==null);
        Assert(ui.PreviewLabel.Text=="生成对比","changing device invalidates preview");
        ui.DeviceBox.SelectedIndex=1;
        ui.Queue.SelectedIndex=0; await Wait(()=>ui.PreviewButton.IsEnabled); Click(ui.PreviewButton);
        Assert(!ui.DeviceBox.IsEnabled && !ui.ScanButton.IsEnabled,"device locked while rendering");
        await Wait(()=>ui.CancelButton.Visibility==Visibility.Collapsed && ui.After.Source!=null); await Task.Delay(350);
        Capture(ui.Content as FrameworkElement,"compare",1);
        var zoom=typeof(Studio).GetMethod("ZoomTo",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
        zoom.Invoke(ui,new object[]{2.5,null}); await Task.Delay(250); Capture(ui.Content as FrameworkElement,"zoom",1);
        zoom.Invoke(ui,new object[]{1d,null}); ui.Width=996; ui.Height=630; await Task.Delay(230); Capture(ui.Content as FrameworkElement,"small",1);
        ui.Model.IsDropDownOpen=true; await Task.Delay(120); Assert(ui.Model.IsDropDownOpen,"model chooser"); ui.Model.IsDropDownOpen=false;
        ui.Model.SelectedIndex=3; ui.Noise.SelectedIndex=3;
        await Wait(()=>ui.ScanButton.IsEnabled);
        Assert(ui.DeviceBox.SelectedIndex>0,"Waifu2x GPU detected and selected");
        ui.Model.SelectedIndex=0; ui.Model.SelectedIndex=4;
        Assert(ui.Noise.SelectedIndex==3 && ui.Noise.IsEnabled,"noise preference survives switching model");
        ui.Model.SelectedIndex=0; ui.Width=1240; ui.Height=784;
        await Wait(()=>ui.ScanButton.IsEnabled && ui.PreviewButton.IsEnabled);
        Assert(ui.DeviceBox.SelectedIndex>0,"latest scan wins on rapid engine changes");
        if(mode=="demo")
        {
            ui.Model.SelectedIndex=1; ui.Queue.SelectedIndex=2; await Wait(()=>ui.PreviewButton.IsEnabled);
            Click(ui.PreviewButton); await Wait(()=>ui.CancelButton.Visibility==Visibility.Collapsed && ui.After.Source!=null);
            await Task.Delay(300); Capture(ui.Content as FrameworkElement,"illustration",1);
            ui.Model.SelectedIndex=0;
        }
        ui.Scope.SelectedIndex=1; await Wait(()=>ui.Queue.Items.Count==4);ui.Scope.SelectedIndex=0;
        if(mode=="preview")return;
        Click(ui.StartButton); await Wait(()=>ui.Curtain.IsVisible); Capture(ui.Content as FrameworkElement,"confirm",1); Assert(ui.Explain.Text.Contains("GPU "),"confirm device before batch"); Click(ui.Decline);
        await Wait(()=>ui.StartButton.IsVisible); Assert(g.CoverImage==cover,"decline writes nothing");
        Click(ui.StartButton); await Wait(()=>ui.Curtain.IsVisible); Click(ui.Accept); await Task.Delay(370); Click(ui.PauseButton); await Wait(()=>ui.Status.Text=="队列已暂停");
        Assert(ui.StartButton.Visibility!=Visibility.Visible,"paused before next image"); Click(ui.PauseButton); await Wait(()=>ui.StartButton.IsVisible);
        Console.WriteLine(ui.Status.Text); foreach (Row r in ui.Queue.Items) Console.WriteLine(r.Detail);
        var results=store.Snapshot(new[]{g.Id,h.Id},true,true);
        var vault=new Vault(run); var options=new Options();
        for(int i=0;i<4;i++){
            bool alpha; var result=results[i]; var size=Images.Inspect(result.Path,out alpha);
            Assert(size.Width==(i%2==0?1200:3840) && size.Height==(i%2==0?1800:2160),"correct output dimensions #"+i);
            var orig=Plan.Prepare(result,vault,options,true,false); Assert(Images.Hash(orig.Source)==Images.Hash(Path.Combine(sample,new[]{"c2.jpg","bg2.jpg","cover.jpg","art.jpg"}[i])),"verified backup #"+i);
            try{Plan.Prepare(result,vault,options,false,false); throw new Exception("did not skip");}catch(Skip ex){Assert(ex.Message=="已超分","skip repeat #"+i);}
        }
        Capture(ui.Content as FrameworkElement,"done",1);
        var manual=api.AddFile(Path.Combine(sample,"t2.png"),h.Id); h.CoverImage=manual; api.Games.Update(h);
        Click(ui.RefreshButton); Click(ui.RestoreButton); await Wait(()=>ui.Curtain.IsVisible); Click(ui.Accept); await Wait(()=>ui.StartButton.IsVisible);
        Console.WriteLine(ui.Status.Text); foreach(Row item in ui.Queue.Items) Console.WriteLine(item.Detail); Assert(h.CoverImage==manual,"new cover untouched");
        var restored=store.Snapshot(new[]{g.Id,h.Id},true,true);
        Assert(Images.Hash(restored[0].Path)==Images.Hash(Path.Combine(sample,"c2.jpg")) && Images.Hash(restored[1].Path)==Images.Hash(Path.Combine(sample,"bg2.jpg")),"byte-identical restoration");
        Click(ui.StartButton); await Wait(()=>ui.Curtain.IsVisible); Click(ui.Accept); await Task.Delay(340); Click(ui.CancelButton); await Wait(()=>ui.StartButton.IsVisible);
        Assert(ui.Status.Text.Contains("取消"),"cancellation");
        var current=store.Snapshot(new[]{g.Id},true,false)[0];
        try{ store.Commit(current,"not-the-same",current.Path,"invalid",()=>{}); throw new Exception("stale allowed"); }catch(IOException){Assert(g.CoverImage==current.Reference,"stale hash rejected");}
        try{ store.Commit(current,Images.Hash(current.Path),Path.Combine(sample,"t2.png"),Images.Hash(Path.Combine(sample,"t2.png")),()=>{throw new IOException("mock disk full");}); throw new Exception("index error ignored"); }catch(IOException){Assert(g.CoverImage==current.Reference && File.Exists(current.Path),"index error rollback");}
        var small=new Asset(Guid.NewGuid(),"Demo",true,"tiny",Path.Combine(sample,"t2.png"));
        var shared = new Game("Shared file"); shared.CoverImage=current.Reference; api.Games.Add(shared);
        var sharedPath=current.Path;
        var sampleFile=Path.Combine(sample,"t2.png");
        store.Commit(current,Images.Hash(sharedPath),sampleFile,Images.Hash(sampleFile),()=>{});
        Assert(File.Exists(sharedPath) && shared.CoverImage==current.Reference,"shared artwork kept");
        var web=new Asset(Guid.NewGuid(),"Network",false,"https://example.invalid/image.jpg",null);
        try{Plan.Prepare(web,vault,options,false,false); throw new Exception("URL not skipped");}catch(Skip){Assert(true,"skip remote background");}
        var engine=new Engine(root);
        var real=await Task.Run(()=>engine.Detect(false,CancellationToken.None));
        var waifu=await Task.Run(()=>engine.Detect(true,CancellationToken.None));
        Assert(real.Length>0 && waifu.Length>0,"both bundled engine probes");
        var invalid=new Options{ Device=GpuDevice.Parse("["+real[0].Id+" Wrong GPU] queueC=1") };
        try {
            using(var f=await Task.Run(()=>engine.Run(Plan.Prepare(small,vault,invalid,false,false),invalid,CancellationToken.None,n=>{})))
                throw new Exception("accepted mismatched device");
        } catch(IOException e) { Assert(e.Message.Contains("核对"),"discard output when device identity changed"); }
        foreach(int m in new[]{0,1,2,3,4,5}) {
            var o=new Options{Model=m,Scale=m==3 ? 4 : 2,Device=m==0 ? real[0] : m==3 ? waifu[0] : GpuDevice.Auto}; var p=Plan.Prepare(small,vault,o,false,false);
            using(var f=await Task.Run(()=>new Engine(root).Run(p,o,CancellationToken.None,n=>{}))) {
                bool alpha; var size=Images.Inspect(f.FilePath,out alpha);Assert(size.Width==150*o.Scale && alpha,"model "+m+" transparency and scale");}
        }
    }
}
