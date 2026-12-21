using System.Diagnostics;
using System.Net.Http;
using System.Text;
using Newtonsoft.Json.Linq;

namespace OpenTaiko;

internal static class COnlineSongs {
	private const string ManifestUrl = "https://yataidon-hiroba.tjadataba.se/song_manifest";
	private static readonly HttpClient HttpClient = new() {
		Timeout = TimeSpan.FromSeconds(120)
	};
	private static readonly object StateLock = new();
	private static readonly object StatusLock = new();
	private static Mirror? CurrentMirror;
	private static bool _isSyncing;

	public static bool IsSyncing {
		get {
			lock (StatusLock) {
				return _isSyncing;
			}
		}
	}

	public static string MirrorDirectory {
		get {
			var uri = new Uri(ManifestUrl);
			return Path.Combine(
				OpenTaiko.strEXEのあるフォルダ,
				"Cache",
				"songs",
				uri.Authority.Replace(':', '_'));
		}
	}

	public static bool Sync() {
		lock (StateLock) {
			if (CurrentMirror != null)
				return true;

			lock (StatusLock) {
				_isSyncing = true;
			}
			try {
				return SyncCore();
			} catch (Exception e) {
				Trace.TraceError($"[COnlineSongs] Sync failed: {e}");
				return false;
			} finally {
				lock (StatusLock) {
					_isSyncing = false;
				}
			}
		}
	}

	public static bool IsManagedChart(string chartPath) {
		lock (StateLock) {
			return CurrentMirror != null && TryGetRelativePath(CurrentMirror.Directory, chartPath, out _);
		}
	}

	public static string GetChartHash(string chartPath) {
		lock (StateLock) {
			if (CurrentMirror == null
				|| !TryGetRelativePath(CurrentMirror.Directory, chartPath, out string relative))
				return "";

			relative = relative.Replace('\\', '/');
			return CurrentMirror.Hashes.TryGetValue(relative, out string[]? hashes)
				? string.Concat(hashes)
				: "";
		}
	}

	public static bool FetchSong(string chartPath) {
		lock (StateLock) {
			if (CurrentMirror == null)
				return true;

			if (!TryGetRelativePath(CurrentMirror.Directory, chartPath, out string chartRelative))
				return true;

			string chartRelativeSlash = chartRelative.Replace('\\', '/');
			int slash = chartRelativeSlash.LastIndexOf('/');
			string prefix = slash < 0 ? "" : chartRelativeSlash[..(slash + 1)];
			var jobs = CurrentMirror.Files
				.Where(file => file.Key.StartsWith(prefix, StringComparison.Ordinal)
					&& !file.Key[prefix.Length..].Contains('/')
					&& !HasCurrent(CurrentMirror, file.Key, file.Value))
				.Select(file => (file.Key, file.Value))
				.ToList();

			if (jobs.Count == 0)
				return true;

			Trace.TraceInformation($"[COnlineSongs] Downloading {jobs.Count} file(s) for {chartPath}");
			bool complete = DownloadFiles(CurrentMirror, jobs);
			SaveDownloaded(CurrentMirror);
			return complete;
		}
	}

	private static bool SyncCore() {
		string mirrorDirectory = MirrorDirectory;
		string manifestPath = Path.Combine(mirrorDirectory, ".manifest");
		Manifest? cached = ReadManifest(manifestPath);
		string? freshBody = FetchManifest(cached?.Version);
		Manifest? fresh = freshBody == null ? null : TryParseManifest(freshBody);

		Manifest? manifest = fresh ?? cached;
		if (manifest == null) {
			Trace.TraceWarning("[COnlineSongs] No online song manifest is available.");
			return false;
		}

		if (fresh != null)
			WriteTextAtomic(manifestPath, freshBody!);

		var mirror = new Mirror {
			Directory = mirrorDirectory,
			FilesUrl = manifest.Repository.TrimEnd('/') + "/media/commit/" + manifest.Commit + "/",
			Files = manifest.Files,
			Hashes = manifest.Hashes
		};

		LoadDownloaded(mirror);

		foreach (var local in mirror.Downloaded.ToList()) {
			string blob = local.Value.StartsWith('~') ? local.Value[1..] : local.Value;
			if (mirror.Files.TryGetValue(local.Key, out string? listedBlob) && listedBlob == blob)
				continue;

			try {
				File.Delete(Path.Combine(mirror.Directory, local.Key.Replace('/', Path.DirectorySeparatorChar)));
			} catch (Exception e) {
				Trace.TraceWarning($"[COnlineSongs] Could not remove stale file {local.Key}: {e.Message}");
			}
			mirror.Downloaded.Remove(local.Key);
		}

		foreach (var stub in manifest.Stubs) {
			if (!IsSafeRelative(stub.Key) || !mirror.Files.TryGetValue(stub.Key, out string? blob))
				continue;

			bool chart = string.Equals(Path.GetExtension(stub.Key), ".tja", StringComparison.OrdinalIgnoreCase)
				&& mirror.Hashes.ContainsKey(stub.Key);
			string marker = chart ? "~" + blob : blob;

			if (mirror.Downloaded.TryGetValue(stub.Key, out string? localBlob)
				&& (localBlob == marker || localBlob == blob)
				&& File.Exists(GetTargetPath(mirror.Directory, stub.Key)))
				continue;

			if (WriteTextAtomic(GetTargetPath(mirror.Directory, stub.Key), stub.Value))
				mirror.Downloaded[stub.Key] = marker;
		}

		var jobs = mirror.Files
			.Where(file => (string.Equals(Path.GetExtension(file.Key), ".tja", StringComparison.OrdinalIgnoreCase)
					|| string.Equals(Path.GetExtension(file.Key), ".def", StringComparison.OrdinalIgnoreCase))
				&& !mirror.Downloaded.ContainsKey(file.Key))
			.Select(file => (file.Key, file.Value))
			.ToList();

		DownloadFiles(mirror, jobs);
		SaveDownloaded(mirror);
		CurrentMirror = mirror;

		Trace.TraceInformation(
			$"[COnlineSongs] Synced {mirror.Files.Count} files, {jobs.Count} downloaded.");
		return true;
	}

	private static string? FetchManifest(string? version) {
		string url = ManifestUrl;
		if (!string.IsNullOrEmpty(version))
			url += (url.Contains('?') ? "&" : "?") + "since=" + Uri.EscapeDataString(version);

		try {
			using var response = HttpClient.GetAsync(url).GetAwaiter().GetResult();
			if (response.StatusCode != System.Net.HttpStatusCode.OK)
				return null;
			return response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
		} catch (Exception e) {
			Trace.TraceWarning($"[COnlineSongs] Could not fetch manifest: {e.Message}");
			return null;
		}
	}

	private static Manifest? ReadManifest(string path) {
		try {
			return File.Exists(path) ? TryParseManifest(File.ReadAllText(path)) : null;
		} catch (Exception e) {
			Trace.TraceWarning($"[COnlineSongs] Could not read cached manifest: {e.Message}");
			return null;
		}
	}

	private static Manifest? TryParseManifest(string json) {
		try {
			var root = JObject.Parse(json);
			if (root["commit"]?.Type != JTokenType.String
				|| root["repo"]?.Type != JTokenType.String
				|| root["files"] is not JObject files
				|| root["stubs"] is not JObject stubs
				|| root["hashes"] is not JObject hashes)
				return null;

			var manifest = new Manifest {
				Version = root["version"]?.Type == JTokenType.String ? root["version"]!.Value<string>() : null,
				Commit = root["commit"]!.Value<string>()!,
				Repository = root["repo"]!.Value<string>()!,
				Files = [],
				Stubs = [],
				Hashes = []
			};

			foreach (var property in files.Properties()) {
				if (property.Value.Type == JTokenType.String && IsSafeRelative(property.Name))
					manifest.Files[property.Name] = property.Value.Value<string>()!;
			}

			foreach (var property in stubs.Properties()) {
				if (property.Value.Type == JTokenType.String && IsSafeRelative(property.Name))
					manifest.Stubs[property.Name] = property.Value.Value<string>()!;
			}

			foreach (var property in hashes.Properties()) {
				if (property.Value is not JArray values || values.Count != 5)
					continue;
				manifest.Hashes[property.Name] = values
					.Select(value => value.Type == JTokenType.String ? value.Value<string>()! : "")
					.ToArray();
			}

			return manifest;
		} catch (Exception e) {
			Trace.TraceWarning($"[COnlineSongs] Invalid manifest: {e.Message}");
			return null;
		}
	}

	private static bool DownloadFiles(Mirror mirror, List<(string Relative, string Blob)> jobs) {
		bool complete = true;
		var resultLock = new object();
		var semaphore = new SemaphoreSlim(16);
		var tasks = jobs.Select(async job => {
			await semaphore.WaitAsync();
			try {
				byte[] bytes = await HttpClient.GetByteArrayAsync(
					mirror.FilesUrl + UrlEncode(job.Relative));
				if (!WriteBytesAtomic(GetTargetPath(mirror.Directory, job.Relative), bytes))
					throw new IOException($"Could not write {job.Relative}");

				lock (mirror.Downloaded) {
					mirror.Downloaded[job.Relative] = job.Blob;
				}
			} catch (Exception e) {
				Trace.TraceWarning($"[COnlineSongs] Could not download {job.Relative}: {e.Message}");
				lock (resultLock) {
					complete = false;
				}
			} finally {
				semaphore.Release();
			}
		});

		Task.WhenAll(tasks).GetAwaiter().GetResult();
		return complete;
	}

	private static void LoadDownloaded(Mirror mirror) {
		string path = Path.Combine(mirror.Directory, ".downloaded");
		if (!File.Exists(path))
			return;

		foreach (string line in File.ReadLines(path)) {
			int space = line.IndexOf(' ');
			if (space >= 0)
				mirror.Downloaded[line[(space + 1)..]] = line[..space];
		}
	}

	private static void SaveDownloaded(Mirror mirror) {
		var body = new StringBuilder();
		foreach (var entry in mirror.Downloaded)
			body.Append(entry.Value).Append(' ').Append(entry.Key).Append('\n');
		WriteTextAtomic(Path.Combine(mirror.Directory, ".downloaded"), body.ToString());
	}

	private static bool HasCurrent(Mirror mirror, string relative, string blob) {
		return mirror.Downloaded.TryGetValue(relative, out string? localBlob)
			&& localBlob == blob
			&& File.Exists(GetTargetPath(mirror.Directory, relative));
	}

	private static string GetTargetPath(string directory, string relative) {
		return Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
	}

	private static bool TryGetRelativePath(string directory, string path, out string relative) {
		relative = "";
		try {
			string fullDirectory = Path.GetFullPath(directory);
			string fullPath = Path.GetFullPath(path);
			if (!IsWithin(fullDirectory, fullPath))
				return false;
			relative = Path.GetRelativePath(fullDirectory, fullPath);
			return relative != "." && !relative.StartsWith(".." + Path.DirectorySeparatorChar)
				&& !Path.IsPathRooted(relative);
		} catch {
			return false;
		}
	}

	private static bool IsWithin(string directory, string path) {
		string relative = Path.GetRelativePath(directory, path);
		return relative != ".."
			&& !relative.StartsWith(".." + Path.DirectorySeparatorChar)
			&& !Path.IsPathRooted(relative);
	}

	private static bool IsSafeRelative(string relative) {
		if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative))
			return false;
		try {
			string full = Path.GetFullPath(Path.Combine(MirrorDirectory, relative));
			return IsWithin(MirrorDirectory, full)
				&& !Path.GetFileName(full).StartsWith('.');
		} catch {
			return false;
		}
	}

	private static string UrlEncode(string path) {
		return string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
	}

	private static bool WriteTextAtomic(string target, string body) {
		return WriteBytesAtomic(target, new UTF8Encoding(false).GetBytes(body));
	}

	private static bool WriteBytesAtomic(string target, byte[] body) {
		string? directory = Path.GetDirectoryName(target);
		if (!string.IsNullOrEmpty(directory))
			Directory.CreateDirectory(directory);

		string temporary = target + ".part";
		try {
			File.WriteAllBytes(temporary, body);
			if (File.Exists(target))
				File.Delete(target);
			File.Move(temporary, target);
			return true;
		} catch (Exception e) {
			Trace.TraceWarning($"[COnlineSongs] Could not write {target}: {e.Message}");
			try {
				File.Delete(temporary);
			} catch {
			}
			return false;
		}
	}

	private sealed class Manifest {
		public string? Version;
		public required string Commit;
		public required string Repository;
		public required Dictionary<string, string> Files;
		public required Dictionary<string, string> Stubs;
		public required Dictionary<string, string[]> Hashes;
	}

	private sealed class Mirror {
		public required string Directory;
		public required string FilesUrl;
		public required Dictionary<string, string> Files;
		public required Dictionary<string, string[]> Hashes;
		public Dictionary<string, string> Downloaded { get; } = [];
	}
}
