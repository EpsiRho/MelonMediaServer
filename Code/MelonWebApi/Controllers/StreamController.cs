using Melon.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using SharpCompress.Common;
using static System.Net.Mime.MediaTypeNames;
using System.Drawing;
using Melon.LocalClasses;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using System.IO;
using Concentus.Enums;
using Concentus.Oggfile;
using Concentus.Structs;
using NAudio.Lame;
using NAudio.Wave.SampleProviders;
using NAudio.Wave;
using Microsoft.Net.Http.Headers;
using Microsoft.Extensions.Primitives;
using DnsClient;

namespace MelonWebApi.Controllers
{
    [ApiController]
    [Route("api/stream")]
    public class StreamController : ControllerBase
    {
        private readonly ILogger<StreamController> _logger;
        public Dictionary<string, MemoryStream> OpusCache { get; set; } = new Dictionary<string, MemoryStream>();

        public StreamController(ILogger<StreamController> logger)
        {
            _logger = logger;
        }

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("connect")]
        public async Task ConnectWebSocket()
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                        .Where(c => c.Type == ClaimTypes.UserData)
                        .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stream/connect", curId, new Dictionary<string, object>());

            if (!HttpContext.WebSockets.IsWebSocketRequest)
            {
                HttpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var webSocket = await HttpContext.WebSockets.AcceptWebSocketAsync();
            args.SendEvent("Websocket connected", 200, Program.mWebApi);
            await StreamManager.AddSocket(webSocket, curId, MelonWebApi.Middleware.TokenRules.SessionId(User)); // runs until the client disconnects

        }
        [Authorize(Roles = "Admin,User")]
        [HttpGet("get-external")]
        public ObjectResult GetDevices()
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                        .Where(c => c.Type == ClaimTypes.UserData)
                        .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stream/get-external", curId, new Dictionary<string, object>());

            args.SendEvent("Sent exernal devices", 200, Program.mWebApi);
            return new ObjectResult(StreamManager.GetDevices(curId)){ StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpGet("play-external")]
        public ObjectResult PlayDevice(string deviceName, string queueId)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                        .Where(c => c.Type == ClaimTypes.UserData)
                        .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stream/play-external", curId, new Dictionary<string, object>()
            {
                { "deviceName", deviceName }, 
                { "queueId", queueId } 
            });
            
            var wss = StreamManager.GetDevice(deviceName, curId);
            if (wss == null)
            {
                args.SendEvent("Device Not Found", 404, Program.mWebApi);
                return new ObjectResult("Device Not Found") { StatusCode = 404 };
            }
            StreamManager.WriteToSocket(wss.Socket, $"PLAY QUEUE:{queueId}");
            args.SendEvent("Sent play to external device", 200, Program.mWebApi);
            return new ObjectResult("Request Sent") { StatusCode = 200 };
        }
        private string CurrentUserId() => ((ClaimsIdentity)User.Identity).Claims
                        .Where(c => c.Type == ClaimTypes.UserData)
                        .Select(c => c.Value).FirstOrDefault();

        /// <summary>
        /// Pauses a device. A device that sent "SET FEATURES:paused" gets "SET PAUSED:true", which is idempotent:
        /// pausing a paused device does nothing. Older devices only know the toggle "PAUSE", so they get that, and the
        /// response says it toggled. <c>paused=false</c> resumes (same as resume-external).
        /// </summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("pause-external")]
        public ObjectResult PauseDevice(string deviceName, bool paused = true) => SendPaused("api/stream/pause-external", deviceName, paused);

        /// <summary>Resumes playback on a device; same rules as <see cref="PauseDevice"/>.</summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("resume-external")]
        public ObjectResult ResumeDevice(string deviceName) => SendPaused("api/stream/resume-external", deviceName, false);

        /// <summary>Flips play/pause on a device, whatever it is doing now (the original PAUSE behavior).</summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("toggle-external")]
        public ObjectResult ToggleDevice(string deviceName) => SendPaused("api/stream/toggle-external", deviceName, null);

        private ObjectResult SendPaused(string route, string deviceName, bool? paused)
        {
            var curId = CurrentUserId();
            var args = new WebApiEventArgs(route, curId, new Dictionary<string, object>()
            {
                { "deviceName", deviceName },
                { "paused", paused }
            });

            var wss = StreamManager.GetDevice(deviceName, curId);
            if (wss == null)
            {
                args.SendEvent("Device Not Found", 404, Program.mWebApi);
                return new ObjectResult("Device Not Found") { StatusCode = 404 };
            }
            if (paused == null || !wss.Features.Contains("paused"))
            {
                StreamManager.WriteToSocket(wss.Socket, "PAUSE");
                args.SendEvent("Sent pause toggle to external device", 200, Program.mWebApi);
                return new ObjectResult(paused == null ? "Request Sent" : "Request Sent (toggled: the device does not support explicit play/pause)") { StatusCode = 200 };
            }
            StreamManager.WriteToSocket(wss.Socket, $"SET PAUSED:{(paused.Value ? "true" : "false")}");
            args.SendEvent(paused.Value ? "Sent pause to external device" : "Sent resume to external device", 200, Program.mWebApi);
            return new ObjectResult("Request Sent") { StatusCode = 200 };
        }

        /// <summary>
        /// Moves a device's playback to <paramref name="position"/> milliseconds into the current track ("SEEK:ms").
        /// Only devices that sent "SET FEATURES:seek" get it; others answer 409.
        /// </summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("seek-external")]
        public ObjectResult SeekDevice(string deviceName, long position)
        {
            var curId = CurrentUserId();
            var args = new WebApiEventArgs("api/stream/seek-external", curId, new Dictionary<string, object>()
            {
                { "deviceName", deviceName },
                { "position", position }
            });

            var wss = StreamManager.GetDevice(deviceName, curId);
            if (wss == null)
            {
                args.SendEvent("Device Not Found", 404, Program.mWebApi);
                return new ObjectResult("Device Not Found") { StatusCode = 404 };
            }
            if (position < 0)
            {
                args.SendEvent("Invalid position", 400, Program.mWebApi);
                return new ObjectResult("Position must be 0 or more milliseconds") { StatusCode = 400 };
            }
            if (!wss.Features.Contains("seek"))
            {
                args.SendEvent("Device does not support seek", 409, Program.mWebApi);
                return new ObjectResult("Device does not support seek") { StatusCode = 409 };
            }
            StreamManager.WriteToSocket(wss.Socket, $"SEEK:{position}");
            args.SendEvent("Sent seek to external device", 200, Program.mWebApi);
            return new ObjectResult("Request Sent") { StatusCode = 200 };
        }

        /// <summary>
        /// Sets a device's repeat mode ("SET REPEAT:off|all|one"). Sets it outright rather than cycling, so a retried
        /// request can't step twice. Only devices that sent "SET FEATURES:repeat" get it; others answer 409. The device
        /// reports the mode it applied in its state ("Repeat"), which is what a controller should show.
        /// </summary>
        [Authorize(Roles = "Admin,User")]
        [HttpPost("repeat-external")]
        public ObjectResult SetDeviceRepeat(string deviceName, string mode)
        {
            var curId = CurrentUserId();
            var args = new WebApiEventArgs("api/stream/repeat-external", curId, new Dictionary<string, object>()
            {
                { "deviceName", deviceName },
                { "mode", mode }
            });

            var normalized = mode?.Trim().ToLowerInvariant();
            if (normalized is not ("off" or "all" or "one"))
            {
                args.SendEvent("Invalid repeat mode", 400, Program.mWebApi);
                return new ObjectResult("Mode must be off, all or one") { StatusCode = 400 };
            }
            var wss = StreamManager.GetDevice(deviceName, curId);
            if (wss == null)
            {
                args.SendEvent("Device Not Found", 404, Program.mWebApi);
                return new ObjectResult("Device Not Found") { StatusCode = 404 };
            }
            if (!wss.Features.Contains("repeat"))
            {
                args.SendEvent("Device does not support repeat", 409, Program.mWebApi);
                return new ObjectResult("Device does not support repeat") { StatusCode = 409 };
            }
            StreamManager.WriteToSocket(wss.Socket, $"SET REPEAT:{normalized}");
            args.SendEvent("Sent repeat to external device", 200, Program.mWebApi);
            return new ObjectResult("Request Sent") { StatusCode = 200 };
        }

        /// <summary>
        /// Sets a device's Audio Lab effect: "SET EFFECT:{json}", the same effect and controls api/download/track-transcode
        /// takes (e.g. {"effect":"slowed-reverb","speedPercent":15,"reverbPercent":25}; "off" turns it off). Checked
        /// like a transcode request, so a device is never told to play something this server can't render. Only devices
        /// that sent "SET FEATURES:effect" get it; others answer 409. The device reports the effect it applied ("Effect").
        /// </summary>
        [Authorize(Roles = "Admin,User")]
        [HttpPost("effect-external")]
        public ObjectResult SetDeviceEffect(string deviceName, string effect, int? speedPercent = null, int? reverbPercent = null,
            int? rotationSeconds = null, int? depthPercent = null, int? bassDb = null, int? distancePercent = null)
        {
            var curId = CurrentUserId();
            var args = new WebApiEventArgs("api/stream/effect-external", curId, new Dictionary<string, object>()
            {
                { "deviceName", deviceName },
                { "effect", effect },
                { "speedPercent", speedPercent },
                { "reverbPercent", reverbPercent },
                { "rotationSeconds", rotationSeconds },
                { "depthPercent", depthPercent },
                { "bassDb", bassDb },
                { "distancePercent", distancePercent }
            });

            var name = effect?.Trim().ToLowerInvariant();
            if (name is null or "" or "none") name = "off";
            bool off = name == "off";
            if (!MelonWebApi.Services.PlaybackEffect.TryParse(off ? null : name, speedPercent, reverbPercent, out _,
                    rotationSeconds, depthPercent, bassDb, distancePercent))
            {
                args.SendEvent("Invalid effect", 400, Program.mWebApi);
                return new ObjectResult("Invalid effect or parameters. Use off, nightcore, slowed-reverb, 8d, bass-boost or other-room with only its supported controls.") { StatusCode = 400 };
            }
            var wss = StreamManager.GetDevice(deviceName, curId);
            if (wss == null)
            {
                args.SendEvent("Device Not Found", 404, Program.mWebApi);
                return new ObjectResult("Device Not Found") { StatusCode = 404 };
            }
            if (!wss.Features.Contains("effect"))
            {
                args.SendEvent("Device does not support effects", 409, Program.mWebApi);
                return new ObjectResult("Device does not support effects") { StatusCode = 409 };
            }
            var command = new System.Text.Json.Nodes.JsonObject { ["effect"] = name };
            if (speedPercent != null) command["speedPercent"] = speedPercent;
            if (reverbPercent != null) command["reverbPercent"] = reverbPercent;
            if (rotationSeconds != null) command["rotationSeconds"] = rotationSeconds;
            if (depthPercent != null) command["depthPercent"] = depthPercent;
            if (bassDb != null) command["bassDb"] = bassDb;
            if (distancePercent != null) command["distancePercent"] = distancePercent;
            StreamManager.WriteToSocket(wss.Socket, "SET EFFECT:" + command.ToJsonString());
            args.SendEvent("Sent effect to external device", 200, Program.mWebApi);
            return new ObjectResult("Request Sent") { StatusCode = 200 };
        }

        /// <summary>
        /// The last playback state a device reported (its own "SET STATE:" JSON, untouched), when it arrived, its queue
        /// and which extra commands it supports. For live updates, watch it over the socket ("WATCH DEVICE:name")
        /// instead of polling this.
        /// </summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("state-external")]
        public ObjectResult DeviceState(string deviceName)
        {
            var curId = CurrentUserId();
            var args = new WebApiEventArgs("api/stream/state-external", curId, new Dictionary<string, object>()
            {
                { "deviceName", deviceName }
            });

            var wss = StreamManager.GetDevice(deviceName, curId);
            if (wss == null)
            {
                args.SendEvent("Device Not Found", 404, Program.mWebApi);
                return new ObjectResult("Device Not Found") { StatusCode = 404 };
            }
            object state = null;
            if (!string.IsNullOrEmpty(wss.StateJson))
            {
                try { state = Newtonsoft.Json.Linq.JToken.Parse(wss.StateJson); }
                catch (Newtonsoft.Json.JsonException) { state = wss.StateJson; }
            }
            args.SendEvent("Sent external device state", 200, Program.mWebApi);
            return new ObjectResult(new
            {
                deviceName = wss.DeviceName,
                currentQueue = wss.CurrentQueue,
                state,
                stateUpdated = string.IsNullOrEmpty(wss.StateJson) ? (DateTime?)null : wss.StateUpdated,
                features = wss.Features.OrderBy(f => f).ToList(),
            }) { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpGet("skip-external")]
        public ObjectResult SkipDevice(string deviceName)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                        .Where(c => c.Type == ClaimTypes.UserData)
                        .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stream/skip-external", curId, new Dictionary<string, object>()
            {
                { "deviceName", deviceName }
            });

            var wss = StreamManager.GetDevice(deviceName, curId);
            if (wss == null)
            {
                args.SendEvent("Device Not Found", 404, Program.mWebApi);
                return new ObjectResult("Device Not Found") { StatusCode = 404 };
            }
            StreamManager.WriteToSocket(wss.Socket, $"SKIP");
            args.SendEvent("Sent skip to external device", 200, Program.mWebApi);
            return new ObjectResult("Request Sent") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpGet("rewind-external")]
        public ObjectResult ReturnDevice(string deviceName)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                        .Where(c => c.Type == ClaimTypes.UserData)
                        .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stream/rewind-external", curId, new Dictionary<string, object>()
            {
                { "deviceName", deviceName }
            });

            var wss = StreamManager.GetDevice(deviceName, curId);
            if (wss == null)
            {
                args.SendEvent("Device Not Found", 404, Program.mWebApi);
                return new ObjectResult("Device Not Found") { StatusCode = 404 };
            }
            StreamManager.WriteToSocket(wss.Socket, $"REWIND");
            args.SendEvent("Sent rewind to external device", 200, Program.mWebApi);
            return new ObjectResult("Request Sent") { StatusCode = 200 };
        }
        [Authorize(Roles = "Admin,User")]
        [HttpGet("volume-external")]
        public ObjectResult SetDeviceVolume(string deviceName, int volume = 50)
        {
            var curId = ((ClaimsIdentity)User.Identity).Claims
                        .Where(c => c.Type == ClaimTypes.UserData)
                        .Select(c => c.Value).FirstOrDefault();
            var args = new WebApiEventArgs("api/stream/volume-external", curId, new Dictionary<string, object>()
            {
                { "deviceName", deviceName },
                { "volume", volume },
            });

            var wss = StreamManager.GetDevice(deviceName, curId);
            if (wss == null)
            {
                args.SendEvent("Device Not Found", 404, Program.mWebApi);
                return new ObjectResult("Device Not Found") { StatusCode = 404 };
            }
            StreamManager.WriteToSocket(wss.Socket, $"VOLUME:{volume}");
            args.SendEvent("Sent volume to external device", 200, Program.mWebApi);
            return new ObjectResult("Request Sent") { StatusCode = 200 };
        }

    }
}
