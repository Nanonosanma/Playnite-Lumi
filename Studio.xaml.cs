using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Lumi
{
    internal sealed class Row : INotifyPropertyChanged
    {
        public Asset Item { get; private set; }
        public string Name => Item.Game;
        public string Caption { get; private set; }
        public string Detail { get; private set; }
        public string Dot { get; private set; }
        public string Tint => Dot=="#53647A" ? "#A4B2C7" : Dot;
        public const string Good="#71E6D2", Bad="#FA9F9C", Active="#82BDFF", Muted="#9AA9BE";
        static readonly SemaphoreSlim decode=new SemaphoreSlim(2);
        BitmapSource thumbnail;
        bool requested;
        public BitmapSource Thumbnail { get { if (!requested) LoadThumb(); return thumbnail; } }
        public event PropertyChangedEventHandler PropertyChanged;
        public Row(Asset item) { Item=item; Ready(); }
        public void Ready() => Set(Item.Path!=null ? "待处理" : string.IsNullOrEmpty(Item.Reference) ? "无图片" : "非本地", "#53647A");
        public void Set(string caption, string color, string detail=null)
        {
            Caption=Item.Kind+"  ·  "+caption; Dot=color; Detail=Name+"\n"+Item.Kind+" · "+(detail??caption);
            PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(null));
        }
        public void Change(Asset item) { Item=item; requested=false; thumbnail=null; }
        async void LoadThumb()
        {
            var a=Item; requested=true;
            if (a.Path==null) return;
            try
            {
                await decode.WaitAsync();
                try
                {
                    var image=await Task.Run(()=>Images.Preview(a.Path,144));
                    if (a!=Item) return;
                    thumbnail=image;
                    PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(Thumbnail)));
                } finally { decode.Release(); }
            } catch { /* A missing thumbnail does not invalidate the rest of the queue. */ }
        }
    }
    public partial class Studio : Window
    {
        readonly IStore store;
        readonly Vault vault;
        readonly Engine engine;
        readonly Guid[] selection;
        readonly string settingsPath;
        List<Row> rows=new List<Row>();
        bool ready, closed, paused, closeWhenDone;
        CancellationTokenSource running, scanning;
        GpuDevice gpu;
        bool bindingDevices, waifuDevices;
        string scanError;
        Render cached;
        int previewVersion, width, height;
        readonly SemaphoreSlim previewLock = new SemaphoreSlim(1);
        double zoom=1, panX, panY, split=.50, percent;
        bool dragging, panning;
        Point last;
        TaskCompletionSource<bool> confirmation;
        Row Current => Queue.SelectedItem as Row;
        static Visibility ShowIf(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
        internal Studio(IStore backend, string data, Guid[] selected)
        {
            store=backend; selection=selected; vault=new Vault(data); engine=new Engine(LumiPlugin.Root);
            settingsPath=Path.Combine(data,"options.xml");
            InitializeComponent();
            var area=SystemParameters.WorkArea;
            Width=Math.Min(Width,area.Width-24); Height=Math.Min(Height,area.Height-20);
            MinWidth=Math.Min(MinWidth,Width); MinHeight=Math.Min(MinHeight,Height);
            if (area.Width<975) { MinWidth=940; Width=940; }
            var icon=Path.Combine(LumiPlugin.Root,"icon.png");
            if (File.Exists(icon)) Icon=Images.Preview(icon,64);
            var saved=Options.Read(settingsPath); gpu=saved.Device;
            Model.ItemsSource=Options.Labels; Model.SelectedIndex=saved.Model;
            Format.ItemsSource=new[]{"JPG  ·  90%   小体积","JPG  ·  95%   高质量","JPG  ·  98%   精细","PNG  ·  无损"};
            Format.SelectedIndex=saved.Lossless ? 3 : saved.Quality==90 ? 0 : saved.Quality==98 ? 2 : 1;
            Tile.ItemsSource=new[]{"64 px","128 px","256 px"}; Tile.SelectedIndex=saved.Tile==64 ? 0 : saved.Tile==256 ? 2 : 1;
            Noise.ItemsSource=new[]{"关闭","0  ·  微弱","1  ·  低","2  ·  中","3  ·  高"}; Noise.SelectedIndex=saved.Noise+1;
            lastNoise=Noise.SelectedIndex; Four.IsChecked=saved.Scale==4; Twice.IsChecked=saved.Scale==2;
            SkipDone.IsChecked=saved.SkipDone; SkipLarge.IsChecked=saved.SkipLarge;
            Scope.ItemsSource=selected.Length==0 ? new[]{"全部游戏"} : new[]{"已选游戏  ·  "+selected.Length+" 款","全部游戏"}; Scope.SelectedIndex=0;
            Loaded+=(s,e)=>{ if (!ready) {ready=true; SetModel(); ScanDevices(); RefreshItems();} };
            Track.SizeChanged+=(s,e)=>Progress(percent);
            PreviewKeyDown+=KeyPress;
        }
        int lastNoise=1;
        void SetModel()
        {
            bool waifu=Model.SelectedIndex>=3;
            if (Noise.Items.Count>1 && Noise.SelectedIndex>=0 && Noise.SelectedIndex<5) lastNoise=Noise.SelectedIndex;
            Noise.ItemsSource=waifu ? new[]{"关闭","0  ·  微弱","1  ·  低","2  ·  中","3  ·  高"} : new[]{"模型内置"};
            Noise.SelectedIndex=waifu ? lastNoise : 0; Noise.IsEnabled=waifu;
            ModelNote.Text=new[]{"适合动画截图和大批量处理。","适合二次元封面。2× 时由 4× 缩小。","适合写实场景。2× 时由 4× 缩小。","适合二次元插画，可微调降噪强度。","快速放大插图，保留清晰轮廓。","适合照片和写实游戏画面。"}[Model.SelectedIndex];
        }
        async void ScanDevices()
        {
            scanning?.Cancel();
            using (var scan=new CancellationTokenSource())
            {
                scanning=scan; scanError=null;
                bool waifu=waifuDevices=Model.SelectedIndex>=3;
                BindDevices(new GpuDevice[0]);
                var devices=new GpuDevice[0];
                try { devices=await Task.Run(()=>engine.Detect(waifu,scan.Token),scan.Token); }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { if (scanning==scan) scanError=ex.Message; }
                finally
                {
                    if (scanning==scan)
                    {
                        scanning=null;
                        if (!closed) BindDevices(devices);
                    }
                }
            }
        }
        void BindDevices(GpuDevice[] devices)
        {
            bindingDevices=true;
            try
            {
                gpu=GpuDevice.Resolve(gpu.Name,devices);
                DeviceBox.ItemsSource=new[]{GpuDevice.Auto}.Concat(devices).ToArray();
                DeviceBox.SelectedItem=gpu.Available ? gpu : null;
            }
            finally { bindingDevices=false; }
            DeviceState();
        }
        void DeviceState()
        {
            int count=DeviceBox.Items.Count-1;
            bool pending=scanning!=null;
            ScanButton.IsEnabled=!pending;
            DevicePending.Visibility=ShowIf(!gpu.Available); DevicePending.Text=gpu.Label;
            DeviceNote.Text=pending ? "检测中…" : !gpu.Available ? "请重新选择" : count>0 ? count+" 张显卡" : scanError!=null ? "检测失败" : "未检测到显卡";
            DeviceNote.Foreground=(Brush)FindResource(!pending && gpu.Available && count>0 ? "Bright" : "Soft");
            DeviceBox.ToolTip=DeviceNote.ToolTip=pending ? "正在检测当前引擎的计算设备…" : !gpu.Available ?
                "原设备缺失或有多张同名显卡，请重新选择设备或改用自动选择。\n"+gpu.Name : count==0 ?
                (scanError??"请检查 Vulkan 驱动后刷新。")+" 仍可尝试自动选择。" : gpu==GpuDevice.Auto ?
                "由当前引擎选择显卡。检测到：\n"+string.Join("\n",DeviceBox.Items.Cast<GpuDevice>().Skip(1).Select(d=>d.Label)) : gpu.Label;
            UpdateActions();
        }
        void UpdateActions()
        {
            StartButton.IsEnabled=running==null && gpu.Available && rows.Count>0;
            PreviewButton.IsEnabled=running==null && gpu.Available && Original.Source!=null;
        }
        void ScanClick(object sender,RoutedEventArgs e)
        {
            if (running!=null || scanning!=null) return;
            ClearCached(); ScanDevices(); Display();
        }
        void DeviceChanged(object sender,SelectionChangedEventArgs e)
        {
            var choice=DeviceBox.SelectedItem as GpuDevice;
            if (bindingDevices || !ready || running!=null || choice==null) return;
            gpu=choice; DeviceState(); ClearCached(); Display();
        }
        Options ReadOptions() => new Options {
            Device=gpu,
            Model=Model.SelectedIndex, Scale=Four.IsChecked==true ? 4 : 2, Tile=new[]{64,128,256}[Tile.SelectedIndex],
            Noise=Model.SelectedIndex>=3 ? Noise.SelectedIndex-1 : lastNoise-1,
            Lossless=Format.SelectedIndex==3, Quality=new[]{90,95,98,95}[Format.SelectedIndex],
            SkipLarge=SkipLarge.IsChecked==true, SkipDone=SkipDone.IsChecked==true };
        void SaveOptions() { try { ReadOptions().Save(settingsPath); } catch (Exception ex) { Status.ToolTip="设置未能保存："+ex.Message; } }
        void OptionChanged(object sender, RoutedEventArgs e)
        {
            if (!ready || running!=null) return;
            if (sender==Model)
            {
                ready=false; SetModel(); ready=true;
                if (waifuDevices!=(Model.SelectedIndex>=3)) ScanDevices();
            }
            if (sender==Noise && Model.SelectedIndex>=3) lastNoise=Noise.SelectedIndex;
            ClearCached(); Display();
        }
        void TypeChanged(object sender,RoutedEventArgs e)
        {
            if (Covers.IsChecked!=true && Backs.IsChecked!=true) { if(sender==Covers) Backs.IsChecked=true; else Covers.IsChecked=true; }
            RefreshItems();
        }
        void FilterChanged(object sender,SelectionChangedEventArgs e) { if (ready) RefreshItems(); }
        void RefreshClick(object sender,RoutedEventArgs e) => RefreshItems();
        void RefreshItems()
        {
            if (running!=null) return;
            try
            {
                ClearCached(); string key=Current?.Item.Key;
                var items=store.Snapshot(selection.Length>0 && Scope.SelectedIndex==0 ? selection : null,Covers.IsChecked==true,Backs.IsChecked==true);
                rows=items.Select(a=>new Row(a)).ToList();
                Queue.ItemsSource=rows;
                CountLabel.Text=rows.Count+" 张";
                Status.Text=rows.Count==0 ? "暂无游戏，请切换处理范围" : "就绪  ·  "+rows.Select(r=>r.Item.GameId).Distinct().Count()+" 款游戏，"+rows.Count+" 项待检查";
                Counter.Text="0 / "+rows.Count; Progress(0);
                Queue.SelectedItem=rows.FirstOrDefault(r=>r.Item.Key==key) ?? rows.FirstOrDefault(r=>r.Item.Path!=null) ?? rows.FirstOrDefault();
                if (Current!=null) Queue.ScrollIntoView(Current); else Display();
                EnabledState(false,false);
            } catch (Exception ex) { Status.Text="无法读取游戏库："+ex.Message; }
        }
        void SelectRow(object sender,SelectionChangedEventArgs e) { if(ready) Display(); }
        void ClearCached()
        {
            if (cached==null) return;
            var item=rows.FirstOrDefault(r=>r.Item.Key==cached.Key);
            if (item!=null && item.Caption.EndsWith("已预览")) item.Ready();
            cached.Dispose(); cached=null;
        }
        async void Display()
        {
            int version=++previewVersion;
            var row=Current; var asset=row?.Item;
            GameTitle.Text=asset?.Game??"暂无图片"; GameTitle.ToolTip=GameTitle.Text; Kind.Text=asset?.Kind??"预览";
            width=height=0; split=0.5; zoom=1; panX=panY=0;
            Original.Source=After.Source=Glow.Source=null; PreviewButton.IsEnabled=false; ZoomTools.IsEnabled=false;
            RightBadge.Visibility=Divider.Visibility=Gesture.Visibility=LeftBadge.Visibility=Arrow.Visibility=Visibility.Collapsed;
            SourceSize.Text=ResultSize.Text=""; PreviewNote.Text=""; Empty.Text=asset==null ? "请选择带有本地图片的游戏" : "正在加载图片…";
            if (asset==null) return;
            var opts=ReadOptions();
            try
            {
                if (asset.Path==null) throw new Skip(string.IsNullOrEmpty(asset.Reference)?"此游戏没有设置"+asset.Kind:"仅处理本地图片，不下载网络资源");
                var preview=cached;
                await previewLock.WaitAsync();
                try
                {
                    if (version!=previewVersion || closed) return;
                    var data=await Task.Run(()=>{
                        if (!File.Exists(asset.Path)) throw new Skip("找不到当前图片");
                        if (new FileInfo(asset.Path).Length > 100 * 1024 * 1024) throw new Skip("单图超过 100 MB");
                        var hash=Images.Hash(asset.Path); string backup=vault.Find(asset,hash), source=backup??asset.Path;
                        bool alpha; var size=Images.Inspect(source,out alpha);
                        string right=preview!=null && preview.Key==asset.Key && preview.Profile==opts.Profile && preview.SourceHash==Images.Hash(source) ? preview.FilePath : backup!=null ? asset.Path : null;
                        bool temp=right!=null && right!=asset.Path;
                        var target=right==null ? new System.Drawing.Size(size.Width*opts.Scale,size.Height*opts.Scale) : Images.Inspect(right,out alpha);
                        return new { Size=size, Target=target, Source=Images.Preview(source,2700), After=right==null ? null : Images.Preview(right,3840), Glow=Images.Preview(source,72), Temp=temp, Applied=backup!=null };
                    });
                    if (version!=previewVersion || closed) return;
                    width=data.Size.Width; height=data.Size.Height;
                    Empty.Text=""; Original.Source=data.Source; After.Source=data.After; Glow.Source=data.Glow;
                    LeftText.Text=data.Applied ? "备份原图" : "原图";
                    RightText.Text=data.Temp ? "超分预览  ·  "+opts.Scale+"×" : "当前游戏图";
                    LeftBadge.Visibility=Arrow.Visibility=Visibility.Visible;
                    RightBadge.Visibility=Divider.Visibility=Gesture.Visibility=ShowIf(data.After!=null);
                    SourceSize.Text=Images.Size(width,height); ResultSize.Text=Images.Size(data.Target.Width,data.Target.Height);
                    PreviewLabel.Text=data.Temp ? "重新预览" : "生成对比";
                    PreviewNote.Text=data.Temp ? "预览未写入游戏库" : data.Applied ? "已应用 · 左侧为备份原图" : "预计输出尺寸 · 对比预览不会替换原图";
                    ZoomTools.IsEnabled=true; UpdateActions(); LayoutPhoto();
                } finally { previewLock.Release(); }
            }
            catch (Exception ex) { if (version==previewVersion) { Empty.Text="无法预览\n"+ex.Message; PreviewNote.Text="已保留原图"; } }
        }
        void LayoutPhoto()
        {
            if (width<=0 || height<=0 || Stage.ActualWidth<1 || Stage.ActualHeight<1) return;
            double w=Stage.ActualWidth,h=Stage.ActualHeight, scale=Math.Min(w/width,h/height)*zoom;
            var radius=new RectangleGeometry(new Rect(0,0,w,h),11,11); Stage.Clip=radius;
            double dx=Math.Max(0,(width*scale-w)/2),dy=Math.Max(0,(height*scale-h)/2);
            panX=Math.Max(-dx,Math.Min(dx,panX)); panY=Math.Max(-dy,Math.Min(dy,panY));
            foreach (var img in new[]{Original,After})
            {
                img.Width=width*scale; img.Height=height*scale;
                img.HorizontalAlignment=HorizontalAlignment.Left; img.VerticalAlignment=VerticalAlignment.Top;
                Canvas.SetLeft(img,(w-img.Width)/2+panX); Canvas.SetTop(img,(h-img.Height)/2+panY);
            }
            double x=w*split;
            BeforeLayer.Clip=After.Source!=null ? new RectangleGeometry(new Rect(0,0,x+0.5,h)) : null;
            AfterLayer.Clip=new RectangleGeometry(new Rect(x,0,w-x,h));
            GestureText.Text=zoom>1 ? "拖动画面平移  ·  双击复位" : "拖动分隔线对比  ·  滚轮缩放";
            Bar.Height=h; Canvas.SetLeft(Bar,x-1); Canvas.SetLeft(Grip,x-20); Canvas.SetTop(Grip,h/2-20);
            ZoomLabel.Content=zoom==1 ? "适应" : zoom.ToString("0.#")+"×";
            Stage.Cursor=After.Source!=null ? Cursors.SizeWE : zoom>1 ? Cursors.Hand : Cursors.Arrow;
        }
        void StageResized(object sender,SizeChangedEventArgs e) => LayoutPhoto();
        void ZoomTo(double value, Point? focus=null)
        {
            double previous=zoom; zoom=Math.Max(1,Math.Min(10,value));
            var center=focus??new Point(Stage.ActualWidth/2,Stage.ActualHeight/2);
            panX=panX*zoom/previous+(center.X-Stage.ActualWidth/2)*(1-zoom/previous);
            panY=panY*zoom/previous+(center.Y-Stage.ActualHeight/2)*(1-zoom/previous);
            LayoutPhoto();
        }
        void Wheel(object s,MouseWheelEventArgs e) { ZoomTo(zoom*(e.Delta>0?1.25:0.8),e.GetPosition(Stage)); e.Handled=true; }
        void ZoomIn(object s,RoutedEventArgs e)=>ZoomTo(zoom*1.25);
        void ZoomOut(object s,RoutedEventArgs e)=>ZoomTo(zoom*.8);
        void Reset(object s,RoutedEventArgs e) { panX=panY=0; split=.5; ZoomTo(1); }
        void Down(object s,MouseButtonEventArgs e)
        {
            if(e.ClickCount==2) {Reset(s,e);return;}
            last=e.GetPosition(Stage); panning=zoom>1 && (After.Source==null || Math.Abs(last.X-split*Stage.ActualWidth)>23);
            dragging=!panning && After.Source!=null;
            if(dragging || panning){ Stage.CaptureMouse(); MovePointer(s,e); }
        }
        void MovePointer(object s,MouseEventArgs e)
        {
            var pos=e.GetPosition(Stage);
            if(panning){ panX+=pos.X-last.X; panY+=pos.Y-last.Y; last=pos; }
            else if(dragging) split=Math.Max(.035,Math.Min(.965,pos.X/Math.Max(Stage.ActualWidth,1)));
            else { Stage.Cursor=(After.Source!=null && (zoom==1 || Math.Abs(pos.X-split*Stage.ActualWidth)<24))?Cursors.SizeWE:zoom>1?Cursors.Hand:Cursors.Arrow; return; }
            LayoutPhoto();
        }
        void Up(object s,MouseButtonEventArgs e) => Stage.ReleaseMouseCapture();
        void Lost(object s,MouseEventArgs e) { dragging=panning=false; }
        void Progress(double fraction) { percent=Math.Max(0,Math.Min(1,fraction)); Fill.Width=percent*Track.ActualWidth; }
        void EnabledState(bool busy,bool single)
        {
            SettingsPane.IsEnabled=Filters.IsEnabled=RefreshButton.IsEnabled=!busy;
            SettingsPane.Opacity=Filters.Opacity=busy?.66:1;
            StartButton.Visibility=RestoreButton.Visibility=ShowIf(!busy); PauseButton.Visibility=ShowIf(busy && !single); CancelButton.Visibility=ShowIf(busy);
            PauseButton.Content="暂停"; CancelButton.IsEnabled=PauseButton.IsEnabled=true;
            RestoreButton.IsEnabled=rows.Count>0;
            UpdateActions();
        }
        void StartClick(object s,RoutedEventArgs e) => Begin(false,false);
        void RestoreClick(object s,RoutedEventArgs e) => Begin(true,false);
        void PreviewClick(object s,RoutedEventArgs e) => Begin(false,true);
        void PauseClick(object s,RoutedEventArgs e)
        {
            paused=!paused; PauseButton.Content=paused ? "继续" : "暂停";
            if(paused) Status.Text="将在当前图片处理完成后暂停";
        }
        void CancelClick(object s,RoutedEventArgs e) => Cancel();
        void Cancel()
        {
            if (running==null) return;
            running.Cancel(); confirmation?.TrySetResult(false); Status.Text="正在取消，已完成的图片会保留…";
            CancelButton.IsEnabled=PauseButton.IsEnabled=false;
        }
        async Task WaitWhilePaused(CancellationToken token)
        {
            if(paused) Status.Text="队列已暂停";
            while(paused) await Task.Delay(120,token);
            token.ThrowIfCancellationRequested();
        }
        void NoClick(object s,RoutedEventArgs e)=>confirmation?.TrySetResult(false);
        void YesClick(object s,RoutedEventArgs e)=>confirmation?.TrySetResult(true);
        async Task<bool> Confirm(bool restore, Options opts, int count,int skip,int fail)
        {
            Question.Text=restore?"恢复原始图片？":"确认批量超分？";
            Summary.Text=(Scope.SelectedIndex==0 && selection.Length!=0 ? "选中范围" : "全部游戏")+"  ·  将"+(restore?"恢复 ":"处理 ")+count+" 张，跳过 "+skip+" 张"+(fail>0?"，异常 "+fail+" 张":"");
            Explain.Text=restore ? "仅恢复与备份记录匹配的图片。手动换过的图片不会被旧备份覆盖。" : Options.Labels[opts.Model]+"   /   "+opts.Scale+"×\n计算设备："+opts.Device.Label+"\n每张原图都会先备份。处理成功后自动替换到游戏库，失败的图片保持不变。";
            Accept.Content=restore?"确认恢复":"备份并超分";
            Curtain.Visibility=Visibility.Visible; Decline.Focus();
            confirmation=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try { return await confirmation.Task; }
            finally { confirmation=null; Curtain.Visibility=Visibility.Collapsed; }
        }
        async void Begin(bool restore,bool single)
        {
            if (running!=null || (single && Current==null) || (!restore && !gpu.Available)) return;
            running=new CancellationTokenSource(); var token=running.Token;
            var opts=ReadOptions(); SaveOptions(); paused=false; EnabledState(true,single); Progress(0);
            var targets=single ? new List<Row>{ Current } : rows;
            int ok=0, skip=0, fail=0, processed=0;
            var readyList=new List<KeyValuePair<Row,Plan>>();
            Row active=null;
            try
            {
                Status.Text="正在检查本地图片与备份…"; Counter.Text="0 / "+targets.Count;
                foreach (var row in targets)
                {
                    active=row; await WaitWhilePaused(token);
                    try
                    {
                        var plan=await Task.Run(()=>Plan.Prepare(row.Item,vault,opts,restore,single),token);
                        row.Set("待处理","#53647A"); readyList.Add(new KeyValuePair<Row,Plan>(row,plan));
                    }
                    catch (Skip ex) { row.Set("跳过",Row.Muted,ex.Message); skip++; if(single) Status.Text=ex.Message; }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { row.Set("检查失败",Row.Bad,ex.Message); fail++; if(single) Status.Text=ex.Message; }
                    processed++; Counter.Text=processed+" / "+targets.Count; Progress((double)processed/targets.Count*.08);
                }
                token.ThrowIfCancellationRequested(); active=null;
                if(readyList.Count==0)
                {
                    if(!single) Status.Text=(restore?"没有匹配的原图备份":"没有符合条件的图片")+"  ·  跳过 "+skip+"，失败 "+fail+"  ·  悬停查看原因";
                    Progress(1); return;
                }
                if (!single && !await Confirm(restore,opts,readyList.Count,skip,fail)) { Status.Text="未执行更改"; Counter.Text="0 / "+targets.Count; Progress(0); return; }
                int done=0;
                foreach (var pair in readyList)
                {
                    await WaitWhilePaused(token);
                    var row=active=pair.Key; var plan=pair.Value;
                    Queue.SelectedItem=row; Queue.ScrollIntoView(row);
                    var description=(single?"生成对比":restore?"恢复":"超分")+"  ·  "+row.Name+" / "+row.Item.Kind;
                    Status.Text=description; Counter.Text=(done+1)+" / "+readyList.Count;
                    row.Set("处理中",Row.Active);
                    int current=done; double latest=0;
                    var ticker=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(120)};
                    ticker.Tick+=(s,e)=>{
                        double n=Volatile.Read(ref latest);
                        Progress(.08+.92*(current+n)/readyList.Count);
                        if(n>0) Counter.Text=(current+1)+" / "+readyList.Count+"    "+(int)(100*n)+"%";
                    };
                    ticker.Start();
                    Render owned=null;
                    try
                    {
                        Render rendered=null; string output=plan.Source, hash=plan.SourceHash;
                        if (restore)
                        {
                            // Use a short, private path: some Playnite importers append temporary suffixes.
                            owned=new Render();
                            output=Path.Combine(owned.Dir,"original"+Path.GetExtension(plan.Source));
                            await Task.Run(()=>{
                                File.Copy(plan.Source,output);
                                if (Images.Hash(output)!=plan.SourceHash) throw new IOException("恢复副本校验失败。");
                            },token);
                        }
                        else
                        {
                            if(!single && cached!=null && cached.Matches(plan,opts)) rendered=cached;
                            else rendered=owned=await Task.Run(()=>engine.Run(plan,opts,token,n=>Volatile.Write(ref latest,n)),token);
                            output=rendered.FilePath; hash=rendered.Hash;
                        }
                        token.ThrowIfCancellationRequested();
                        if (single)
                        {
                            ClearCached(); cached=owned; owned=null; row.Set("已预览",Row.Good); ok++;
                            Status.Text="对比已生成，游戏库未更改"; if(Current!=row) Queue.SelectedItem=row; else Display();
                        }
                        else if (hash==plan.CurrentHash)
                        { row.Set("结果相同",Row.Muted); skip++; }
                        else
                        {
                            var backup=restore ? null : await Task.Run(()=>vault.Keep(plan.Item,plan.Source,plan.SourceHash),token);
                            token.ThrowIfCancellationRequested();
                            var result=store.Commit(plan.Item,plan.CurrentHash,output,hash,()=>{ if(!restore) vault.Index(plan.Item,backup,hash); });
                            row.Change(result); row.Set(restore?"已恢复":"已超分",Row.Good); ok++;
                            if(cached!=null && cached.Key==result.Key) ClearCached();
                            if(Current==row) Display();
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { row.Set("失败",Row.Bad,ex.Message); fail++; if(single) Status.Text="对比失败："+ex.Message; }
                    finally { ticker.Stop(); owned?.Dispose(); }
                    done++; Progress(.08+.92*done/readyList.Count); Counter.Text=done+" / "+readyList.Count; active=null;
                }
                if(!single) Status.Text=(restore ? "恢复完成" : "超分完成")+"  ·  成功 "+ok+"    跳过 "+skip+"    失败 "+fail+(fail+skip>0?"  ·  悬停查看原因":"");
            }
            catch (OperationCanceledException) { active?.Set("已取消",Row.Muted); Status.Text="已取消  ·  成功 "+ok+"，跳过 "+skip+"，失败 "+fail; }
            catch (Exception ex) { Status.Text="任务中止："+ex.Message; active?.Set("失败",Row.Bad,ex.Message); }
            finally
            {
                running.Dispose(); running=null; paused=false; EnabledState(false,false);
                Status.ToolTip=Status.Text;
                if(closeWhenDone && !closed) Close();
            }
        }
        void OpenFolder(object sender,RoutedEventArgs e)
        {
            try { Directory.CreateDirectory(vault.Root); Process.Start(new ProcessStartInfo(vault.Root){ UseShellExecute=true }); }
            catch (Exception ex) { Status.Text=ex.Message; }
        }
        void KeyPress(object s,KeyEventArgs e)
        {
            if(e.Key==Key.Escape && !(Keyboard.FocusedElement is ComboBox && ((ComboBox)Keyboard.FocusedElement).IsDropDownOpen))
            { if(confirmation!=null) confirmation.TrySetResult(false); else if(running!=null) Cancel(); else Close(); e.Handled=true; }
        }
        void DragTitle(object s,MouseButtonEventArgs e)
        {
            if(e.ClickCount==2) Maximize(s,e); else if(e.LeftButton==MouseButtonState.Pressed && WindowState!=WindowState.Maximized) DragMove();
        }
        void Minimize(object s,RoutedEventArgs e) => WindowState=WindowState.Minimized;
        void Maximize(object s,RoutedEventArgs e)=> WindowState=WindowState==WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        void Exit(object s,RoutedEventArgs e)=>Close();
        protected override void OnClosing(CancelEventArgs e)
        {
            if(running!=null) { closeWhenDone=true; e.Cancel=true; Cancel(); }
            base.OnClosing(e);
        }
        protected override void OnClosed(EventArgs e)
        {
            closed=true; scanning?.Cancel(); running?.Cancel(); confirmation?.TrySetResult(false); ++previewVersion;
            if(ready) SaveOptions(); ClearCached(); base.OnClosed(e);
        }
    }
}
