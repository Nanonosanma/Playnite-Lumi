using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;

namespace Lumi
{
    internal static class Images
    {
        internal static string Hash(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
        internal static string Size(int w, int h) => w + " × " + h;
        internal static BitmapSource Preview(string path, int max)
        {
            using (var s = File.OpenRead(path))
            {
                if (s.Length > 100 * 1024 * 1024) throw new IOException("图片文件过大。");
                var b = new BitmapImage();
                b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad;
                b.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                b.StreamSource = s;
                using (var info = Image.FromStream(s, false, false))
                {
                    if ((long)info.Width * info.Height > 50000000L) throw new IOException("图片过大，已跳过。");
                    if (Math.Max(info.Width, info.Height) > max)
                    {
                        if (info.Width >= info.Height) b.DecodePixelWidth = max;
                        else b.DecodePixelHeight = max;
                    }
                }
                s.Position = 0; b.EndInit(); b.Freeze(); return b;
            }
        }
        // Preserve transparency, and refuse animated PNG rather than silently discarding frames.
        static bool AnimatedPng(string path)
        {
            using (var s = File.OpenRead(path))
            using (var r = new BinaryReader(s))
            {
                s.Position = 8;
                while (s.Position + 12 <= s.Length)
                {
                    long count = (long)r.ReadByte() << 24 | (long)r.ReadByte() << 16 | (long)r.ReadByte() << 8 | r.ReadByte();
                    string chunk = System.Text.Encoding.ASCII.GetString(r.ReadBytes(4));
                    if (chunk == "acTL") return true;
                    if (chunk == "IDAT" || chunk == "IEND") return false;
                    s.Position += count + 4;
                }
            }
            return true;
        }
        internal static Size Inspect(string path, out bool alpha)
        {
            if (new FileInfo(path).Length > 100 * 1024 * 1024) throw new Skip("单图超过 100 MB");
            using (var img = Image.FromFile(path, false))
            {
                bool png = img.RawFormat.Guid == ImageFormat.Png.Guid;
                if (!png && img.RawFormat.Guid != ImageFormat.Jpeg.Guid && img.RawFormat.Guid != ImageFormat.Bmp.Guid)
                    throw new Skip("仅处理静态 JPG、PNG、BMP");
                if (png && AnimatedPng(path)) throw new Skip("不处理动态 PNG");
                if (img.PropertyIdList.Contains(0x112) && BitConverter.ToUInt16(img.GetPropertyItem(0x112).Value,0) > 1)
                    throw new Skip("图片包含旋转标记，请先校正方向");
                alpha = Image.IsAlphaPixelFormat(img.PixelFormat) || (img.Flags & (int)ImageFlags.HasAlpha) != 0 ||
                    ((img.PixelFormat & PixelFormat.Indexed) != 0 && img.Palette.Entries.Any(c => c.A != 255));
                return img.Size;
            }
        }
        internal static void ToPng(string input, string path)
        {
            using (var source = Image.FromFile(input, false)) source.Save(path, ImageFormat.Png);
        }
        internal static string Encode(string dir, string raw, Size source, int native, Options options, bool alpha)
        {
            int w = source.Width * options.Scale, h = source.Height * options.Scale;
            bool png = options.Lossless || alpha;
            string file = Path.Combine(dir, png ? "result.png" : "result.jpg");
            using (var image = new Bitmap(raw))
            {
                if (image.Width != source.Width * native || image.Height != source.Height * native)
                    throw new IOException("引擎返回了意外的分辨率。");
                if (alpha && !Image.IsAlphaPixelFormat(image.PixelFormat)) throw new IOException("输出丢失透明通道。");
                if (native == options.Scale && png) File.Copy(raw, file);
                else if (native == options.Scale) Save(image, file, false, options.Quality);
                else
                {
                    using (var resized = new Bitmap(w, h, alpha ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb))
                    {
                        using (var graphics = Graphics.FromImage(resized))
                        using (var attrs = new ImageAttributes())
                        {
                            graphics.CompositingMode = CompositingMode.SourceCopy;
                            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            attrs.SetWrapMode(WrapMode.TileFlipXY);
                            graphics.DrawImage(image, new Rectangle(0,0,w,h),0,0,image.Width,image.Height,GraphicsUnit.Pixel,attrs);
                        }
                        Save(resized, file, png, options.Quality);
                    }
                }
            }
            if (new FileInfo(file).Length > 100 * 1024 * 1024) throw new IOException("成品超过 100 MB，请改用 JPG 或降低倍率。");
            using (var s = File.OpenRead(file))
            using (var check = Image.FromStream(s, false, true))
            {
                if (check.Width != w || check.Height != h || (alpha && !Image.IsAlphaPixelFormat(check.PixelFormat)))
                    throw new IOException("成品图校验失败。");
            }
            return file;
        }
        static void Save(Image image, string file, bool png, int quality)
        {
            if (png) { image.Save(file, ImageFormat.Png); return; }
            var codec = ImageCodecInfo.GetImageEncoders().First(x => x.FormatID == ImageFormat.Jpeg.Guid);
            using (var args = new EncoderParameters(1))
            {
                args.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
                image.Save(file, codec, args);
            }
        }
    }
}
