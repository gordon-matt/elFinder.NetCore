using elFinder.NetCore.Ffmpeg;
using elFinder.NetCore.Helpers;
using elFinder.NetCore.Web;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;

var builder = WebApplication.CreateBuilder(args);

// Extensions listed under elFinder:MimeTypeMap override the built-in map and can add new ones.
MimeHelper.Configure(builder.Configuration);

// Add services to the container.
builder.Services.AddControllersWithViews(); // Register MVC services

// Set upload size limit to maximum value. Change this if you want to limit the upload size.
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = int.MaxValue);
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = int.MaxValue);

var app = builder.Build();

// Video thumbnails need ffmpeg and ffprobe. A prebuilt copy is downloaded into ./ffmpeg
// only when neither is already installed. That folder is gitignored. The download is GPL-licensed.
var ffmpegLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("FFmpeg");
try
{
    await FfmpegBootstrap.EnsureAsync(
        new FfmpegBootstrapOptions
        {
            PreferLinuxSystemDirectory = true,
            SearchWellKnownLocations = true,
            SearchApplicationDirectories = true,
            DownloadDirectory = Path.Combine(app.Environment.ContentRootPath, "ffmpeg"),
            DownloadIfMissing = true,
            RequireFfprobe = true
        },
        ffmpegLogger);
}
catch (Exception ex)
{
    ffmpegLogger.LogWarning(ex, "FFmpeg setup failed. Video thumbnails are disabled.");
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/error");
    app.UseHsts();
}

app.UseHttpsRedirection();

// The built-in static-file map has no .mkv entry. Unknown types are skipped, then nothing else
// handles /Files and the browser gets a 404. Playback uses that URL because the demo volume publishes it.
var contentTypes = new FileExtensionContentTypeProvider();
contentTypes.Mappings[".mkv"] = MimeHelper.GetMimeType(".mkv");
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = contentTypes
});
app.UseRouting();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

PathHelper.WebRootPath = app.Environment.WebRootPath;

app.Run();