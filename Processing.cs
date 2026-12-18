using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;

namespace Lumi
{
    internal sealed class Asset
    {
        public readonly Guid GameId;
        public readonly string Game, Reference, Path;
        public readonly bool Cover;
        public string Kind => Cover ? "封面" : "背景";
        public string Key => GameId.ToString("N") + (Cover ? "C" : "B");
        public Asset(Guid gameId, string game, bool cover, string reference, string path)
        { GameId=gameId; Game=game; Cover=cover; Reference=reference; Path=path; }
    }
    internal sealed class Skip : Exception { public Skip(string message) : base(message) {} }
    internal sealed class GpuDevice
    {
        public static readonly GpuDevice Auto=new GpuDevice(-1,"");
        static readonly Regex queue=new Regex(@"^\s*\[(\d+)\s+(.+?)\]\s+queueC=",RegexOptions.CultureInvariant);
        public readonly int Id;
        public readonly string Name;
        GpuDevice(int id,string name) { Id=id; Name=name; }
        public bool Available => Id>=0 || this==Auto;
        public string Label => this==Auto ? "自动选择  ·  由引擎决定" : (Available ? "GPU "+Id+"  ·  " : "待确认  ·  ")+Name;
        public string ShortLabel => Id>=0 ? "["+Id+"]  "+Name : Label;
        public string Argument
        {
            get
            {
                if (!Available) throw new InvalidOperationException("请重新选择计算设备。");
                return this==Auto ? "" : " -g "+Id.ToString(CultureInfo.InvariantCulture);
            }
        }
        public static GpuDevice Parse(string line)
        {
            var m=queue.Match(line); int id;
            if (!m.Success || !int.TryParse(m.Groups[1].Value,out id) || id<0 || id>=65535) return null;
            string name=m.Groups[2].Value.Trim();
            return name.Length==0 ? null : new GpuDevice(id,name);
        }
        public static GpuDevice[] List(string output)
        {
            return output.Split('\n').Select(Parse).Where(d=>d!=null).GroupBy(d=>d.Id)
                .Where(g=>g.All(d=>d.Name==g.First().Name)).Select(g=>g.First()).OrderBy(d=>d.Id).ToArray();
        }
        // NCNN indices are local to a particular run/engine, not Windows adapter numbers.
        public static GpuDevice Resolve(string name, IEnumerable<GpuDevice> devices)
        {
            if (string.IsNullOrEmpty(name)) return Auto;
            var matches=devices.Where(d=>string.Equals(d.Name,name,StringComparison.OrdinalIgnoreCase)).ToArray();
            return matches.Length==1 ? matches[0] : new GpuDevice(-2,name);
        }
    }
    internal sealed class Options
    {
        public int Model, Scale=2, Noise=0, Tile=128, Quality=95;
        public bool Lossless, SkipDone=true, SkipLarge=true;
        public GpuDevice Device=GpuDevice.Auto;
        public static readonly string[] Models = { "realesr-animevideov3", "realesrgan-x4plus-anime", "realesrgan-x4plus", "models-cunet", "models-upconv_7_anime_style_art_rgb", "models-upconv_7_photo" };
        public static readonly string[] Labels = { "Real-ESRGAN  ·  动漫快速", "Real-ESRGAN  ·  插画精细", "Real-ESRGAN  ·  写实精细", "Waifu2x  ·  CUnet", "Waifu2x  ·  动漫快速", "Waifu2x  ·  照片快速" };
        public bool Waifu => Model >= 3;
        public int Native => Model == 1 || Model == 2 ? 4 : Scale;
        public string Profile => string.Join("/", Model, Scale, Noise, Tile, Quality, Lossless, Device.Id, Device.Name);
        public static Options Read(string path)
        {
            var o = new Options();
            try
            {
                var x = XElement.Load(path);
                int m=(int)x.Attribute("model"), n=(int)x.Attribute("noise"), t=(int)x.Attribute("tile"), q=(int)x.Attribute("quality");
                o.Device=GpuDevice.Resolve((string)x.Attribute("gpu"),Enumerable.Empty<GpuDevice>());
                o.Model=m>=0 && m<Models.Length ? m : 0; o.Noise=n>=-1 && n<=3 ? n : 0;
                o.Tile=t==64 || t==256 ? t : 128; o.Quality=q==90 || q==98 ? q : 95;
                o.Scale=(int)x.Attribute("scale")==4 ? 4 : 2;
                o.Lossless=(bool)x.Attribute("png"); o.SkipLarge=(bool)x.Attribute("large"); o.SkipDone=(bool)x.Attribute("done");
            } catch { /* Missing or invalid preferences use validated defaults. */ }
            return o;
        }
        public void Save(string path)
        {
            new XElement("Lumi",new XAttribute("model",Model),new XAttribute("noise",Noise),new XAttribute("tile",Tile),
                new XAttribute("quality",Quality),new XAttribute("scale",Scale),new XAttribute("png",Lossless),
                new XAttribute("large",SkipLarge),new XAttribute("done",SkipDone),new XAttribute("gpu",Device.Name)).Save(path);
        }
    }
    // Each output hash points at its original. Changing a cover starts a new independent history.
    internal sealed class Vault
    {
        public readonly string Root;
        public Vault(string data) { Root=Path.Combine(data,"Backups"); }
        string Folder(Asset a) => Path.Combine(Root, a.GameId.ToString("N"), a.Cover ? "Cover" : "Background");
        public string Find(Asset a, string hash)
        {
            string dir=Folder(a), map=Path.Combine(dir, hash+".ref");
            if (!File.Exists(map)) return null;
            string name=File.ReadAllText(map).Trim();
            if (name.Length < 68 || name.Length > 69 || !name.Take(64).All(Uri.IsHexDigit) || !new[]{".jpg",".jpeg",".png",".bmp"}.Contains(name.Substring(64)))
                throw new IOException("原图索引异常，已保护当前图片。");
            string original=Path.Combine(dir,name);
            if (!File.Exists(original) || Images.Hash(original)!=name.Substring(0,64)) throw new IOException("原图备份缺失或损坏。");
            return original;
        }
        public string Keep(Asset a, string original, string hash)
        {
            string dir=Folder(a); Directory.CreateDirectory(dir);
            string backup=Path.Combine(dir,hash+Path.GetExtension(original).ToLowerInvariant());
            if (!File.Exists(backup))
            {
                string tmp=Path.Combine(dir,Guid.NewGuid().ToString("N")+".tmp");
                try
                {
                    File.Copy(original,tmp);
                    if (Images.Hash(tmp)!=hash) throw new IOException("原图在备份时发生变化。");
                    File.Move(tmp,backup);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
            if (Images.Hash(backup)!=hash) throw new IOException("原图备份校验失败。");
            return backup;
        }
        public void Index(Asset a, string backup, string resultHash)
        {
            var dir=Folder(a); string map=Path.Combine(dir,resultHash+".ref"), name=Path.GetFileName(backup);
            if (File.Exists(map))
            {
                if (File.ReadAllText(map).Trim()!=name) throw new IOException("已有不同来源的成品，请检查备份。");
                return;
            }
            var tmp=Path.Combine(dir,Guid.NewGuid().ToString("N")+".tmp");
            try { File.WriteAllText(tmp,name); File.Move(tmp,map); }
            finally { if(File.Exists(tmp)) File.Delete(tmp); }
        }
    }
    internal sealed class Plan
    {
        public Asset Item;
        public string CurrentHash, Source, SourceHash;
        public Size Size;
        public bool Alpha, Restore;
        public static Plan Prepare(Asset a, Vault vault, Options o, bool restore, bool preview)
        {
            if (string.IsNullOrEmpty(a.Reference)) throw new Skip("无图片");
            if (a.Path==null) throw new Skip("非本地图片");
            if (!File.Exists(a.Path)) throw new Skip("文件不存在");
            if (!new[]{".jpg",".jpeg",".png",".bmp"}.Contains(Path.GetExtension(a.Path).ToLowerInvariant())) throw new Skip("暂不支持此格式");
            if (new FileInfo(a.Path).Length > 100 * 1024 * 1024) throw new Skip("单图超过 100 MB");
            string hash=Images.Hash(a.Path), previous=vault.Find(a,hash);
            if (restore && previous==null) throw new Skip("当前图片没有对应备份");
            if (!restore && !preview && previous!=null && o.SkipDone) throw new Skip("已超分");
            var plan=new Plan { Item=a, CurrentHash=hash, Restore=restore, Source=previous??a.Path };
            plan.SourceHash=previous==null ? hash : Images.Hash(previous);
            plan.Size=Images.Inspect(plan.Source,out plan.Alpha);
            if (!restore)
            {
                if (!preview && o.SkipLarge && Math.Max(plan.Size.Width,plan.Size.Height)>=(a.Cover ? 1800 : 3840)) throw new Skip("已达到目标长边");
                if ((long)plan.Size.Width*plan.Size.Height*o.Native*o.Native>36000000L || Math.Max(plan.Size.Width,plan.Size.Height)*o.Native>12000)
                    throw new Skip("中间图过大，请使用快速模型或 2×");
            }
            return plan;
        }
    }
    internal sealed class Render : IDisposable
    {
        public readonly string Dir;
        public string FilePath, Hash, Profile, Key, SourceHash;
        public Render() { Dir=Path.Combine(Path.GetTempPath(),"Lumi-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Dir); }
        public bool Matches(Plan p, Options o) => Key==p.Item.Key && Profile==o.Profile && SourceHash==p.SourceHash && File.Exists(FilePath) && Images.Hash(FilePath)==Hash;
        public void Dispose()
        {
            try { if (Directory.Exists(Dir)) Directory.Delete(Dir,true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
    internal sealed class Engine
    {
        readonly string engines;
        public Engine(string root) { engines=Path.Combine(root,"Engines"); }
        string Executable(bool waifu) => Path.Combine(engines,waifu ? "Waifu" : "Real",waifu ? "waifu2x-ncnn-vulkan.exe" : "realesrgan-ncnn-vulkan.exe");
        static ProcessStartInfo StartInfo(string exe,string args) => new ProcessStartInfo(exe,args) {
            WorkingDirectory=Path.GetDirectoryName(exe),UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true };
        public GpuDevice[] Detect(bool waifu,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            // The bundled CLIs enumerate Vulkan adapters before rejecting an out-of-range ID.
            // Use only our own icon, never game artwork. No output or successful exit is required.
            using(var scratch=new Render())
            {
                var icon=Path.Combine(Path.GetDirectoryName(engines),"icon.png");
                var args="-i \""+icon+"\" -o \""+Path.Combine(scratch.Dir,"probe.png")+"\" -g 65535";
                using(var child=new Process { StartInfo=StartInfo(Executable(waifu),args) })
                {
                    child.Start();
                    var stdout=child.StandardOutput.ReadToEndAsync(); var stderr=child.StandardError.ReadToEndAsync();
                    var watch=Stopwatch.StartNew();
                    while (!child.WaitForExit(100))
                    {
                        if (!token.IsCancellationRequested && watch.Elapsed.TotalSeconds<10) continue;
                        try { child.Kill(); } catch (InvalidOperationException) { }
                        child.WaitForExit(1000); token.ThrowIfCancellationRequested();
                        throw new TimeoutException("设备检测超时，请检查 Vulkan 驱动后刷新。");
                    }
                    token.ThrowIfCancellationRequested();
                    return GpuDevice.List(stderr.GetAwaiter().GetResult()+"\n"+stdout.GetAwaiter().GetResult());
                }
            }
        }
        public Render Run(Plan p, Options o, CancellationToken token, Action<double> progress)
        {
            token.ThrowIfCancellationRequested();
            var output=new Render { Key=p.Item.Key, SourceHash=p.SourceHash, Profile=o.Profile };
            try
            {
                string exe=Executable(o.Waifu), folder=Path.GetDirectoryName(exe);
                string deviceArgument=o.Device.Argument;
                string model=Options.Models[o.Model];
                if (!File.Exists(exe) || !Directory.Exists(Path.Combine(folder,o.Waifu ? model : "models"))) throw new FileNotFoundException("超分引擎缺失，请重新安装完整插件包。");
                string input=Path.Combine(output.Dir,"source.png"), raw=Path.Combine(output.Dir,"raw.png");
                Images.ToPng(p.Source,input);
                if (Images.Hash(p.Source)!=p.SourceHash) throw new IOException("源文件已变动，请重试。");
                var args="-i \""+input+"\" -o \""+raw+"\" -s "+o.Native+" -t "+o.Tile+" -j 1:1:1 "+
                    (o.Waifu ? "-m "+model+" -n "+o.Noise : "-m models -n "+model)+deviceArgument;
                var start=StartInfo(exe,args);
                token.ThrowIfCancellationRequested();
                using (var child=new Process { StartInfo=start })
                {
                    var errors=new StringBuilder(); bool confirmed=o.Device==GpuDevice.Auto;
                    DataReceivedEventHandler read=(sender,e)=>{
                        if (string.IsNullOrWhiteSpace(e.Data)) return;
                        double n;
                        if (e.Data.EndsWith("%") && double.TryParse(e.Data.TrimEnd('%'), NumberStyles.Float,CultureInfo.InvariantCulture,out n))
                            progress(Math.Max(0,Math.Min(0.95,n/105)));
                        else lock(errors)
                        {
                            if (!confirmed)
                            {
                                var gpu=GpuDevice.Parse(e.Data);
                                if (gpu!=null && gpu.Id==o.Device.Id && gpu.Name==o.Device.Name) confirmed=true;
                            }
                            if (errors.Length>1400) errors.Clear(); errors.AppendLine(e.Data);
                        }
                    };
                    child.OutputDataReceived+=read; child.ErrorDataReceived+=read;
                    child.Start(); child.BeginOutputReadLine(); child.BeginErrorReadLine();
                    var watch=Stopwatch.StartNew();
                    while (!child.WaitForExit(120))
                    {
                        if (!token.IsCancellationRequested && watch.Elapsed.TotalMinutes < 20) continue;
                        try { child.Kill(); } catch (InvalidOperationException) { }
                        child.WaitForExit(); token.ThrowIfCancellationRequested(); throw new TimeoutException("单张图片运行超过 20 分钟。");
                    }
                    child.WaitForExit(); token.ThrowIfCancellationRequested();
                    if (!confirmed) throw new IOException("无法核对所选显卡，请刷新计算设备后重试。原图未更改。");
                    if (child.ExitCode!=0 || !File.Exists(raw)) throw new IOException("引擎未生成图片，请检查 Vulkan 驱动或调小分块。代码："+child.ExitCode+"\n"+errors);
                }
                progress(0.96); token.ThrowIfCancellationRequested();
                output.FilePath=Images.Encode(output.Dir,raw,p.Size,o.Native,o,p.Alpha);
                output.Hash=Images.Hash(output.FilePath);
                File.Delete(raw); File.Delete(input);
                token.ThrowIfCancellationRequested(); return output;
            }
            catch { output.Dispose(); throw; }
        }
    }
}
