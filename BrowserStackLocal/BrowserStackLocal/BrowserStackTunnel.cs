using System;
using System.IO;
using System.Diagnostics;
using System.Text;
using System.Net;

using System.Security.AccessControl;
using System.Security.Principal;
using Newtonsoft.Json.Linq;


using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Newtonsoft.Json;

namespace BrowserStack
{
  public enum LocalState { Idle, Connecting, Connected, Error, Disconnected };

  public class BrowserStackTunnel : IDisposable
  {
    private static readonly string[] AllowedDownloadHosts = new string[] { "browserstack.com" };
    private static readonly string[] AllowedDownloadHostSuffixes = new string[] { ".browserstack.com" };

    static readonly string uname = Util.GetUName();
    static readonly string binaryName = GetBinaryName();

    private static string userAgent = "";
    private string sourceUrl = null;
    private bool isFallbackEnabled = false;
    private Exception downloadFailureException = null;

    // Set via SetProxy(...) before fetchSourceUrl / downloadBinary; otherwise the
    // binary download bypasses the user's proxy even when -proxyHost is passed
    // through to the running binary via argumentString.
    private string proxyHost = null;
    private int proxyPort = 0;

    static readonly string homepath = !IsWindows() ?
                                        Environment.GetFolderPath(Environment.SpecialFolder.Personal) :
                                        Environment.ExpandEnvironmentVariables("%HOMEDRIVE%%HOMEPATH%");
    public static readonly string[] basePaths = new string[] {
      Path.Combine(homepath, ".browserstack"),
      Directory.GetCurrentDirectory(),
      Path.GetTempPath() };

    public int basePathsIndex = -1;
    protected string binaryAbsolute = "";
    protected List<string> binaryArguments = new List<string>();

    protected StringBuilder output;
    public LocalState localState;
    protected string logFilePath = "";
    protected FileSystemWatcher logfileWatcher;

    Process process = null;

    static bool IsDarwin(string osName)
    {
      return osName.Contains("darwin");
    }


    static bool IsWindows()
    {
      return Environment.OSVersion.VersionString?.ToLower().Contains("windows") ?? false;
    }

    static bool IsLinux(string osName)
    {
      return osName.Contains("linux");
    }

    static bool IsAlpine()
    {
      try
      {
        string[] output = Util.RunShellCommand("grep", "-w \'NAME\' /etc/os-release");
        return output[0]?.ToLower()?.Contains("alpine") ?? false;
      }
      catch (System.Exception ex)
      {
        Console.WriteLine("Exception while check isAlpine " + ex);
      }
      return false;
    }

    public static string GetBinaryName()
    {
      if (IsWindows()) return "BrowserStackLocal.exe";
      if (IsDarwin(uname)) return "BrowserStackLocal-darwin-x64";

      if (IsLinux(uname))
      {
          if (IsArm64()) return "BrowserStackLocal-linux-arm64";
          if (Util.Is64BitOS())
          {
            return IsAlpine() ? "BrowserStackLocal-alpine" : "BrowserStackLocal-linux-x64";
          }
          return "BrowserStackLocal-linux-ia32";
      }

      return "BrowserStackLocal.exe";
    }

    static bool IsArm64()
    {
      return RuntimeInformation.OSArchitecture == Architecture.Arm64;
    }

    public virtual void SetProxy(string host, int port)
    {
      proxyHost = host;
      proxyPort = port;
    }

    public virtual void addBinaryPath(string binaryAbsolute, string accessKey, bool fallbackEnabled = false, Exception failureException = null)
    {
      if (basePathsIndex == -1)
      {
        /* Called at most twice (primary & a fallback) */
        isFallbackEnabled = fallbackEnabled;
        downloadFailureException = failureException;
        fetchSourceUrl(accessKey);
      }
      if (binaryAbsolute == null || binaryAbsolute.Trim().Length == 0)
      {
        binaryAbsolute = Path.Combine(basePaths[++basePathsIndex], binaryName);
      }
      this.binaryAbsolute = binaryAbsolute;
    }

    public virtual void addBinaryArguments(List<string> binaryArguments)
    {
      this.binaryArguments = binaryArguments ?? new List<string>();
    }

    public BrowserStackTunnel(string userAgentParam)
    {
      userAgent = userAgentParam;
      localState = LocalState.Idle;
      output = new StringBuilder();
    }

    public virtual void fallbackPaths()
    {
      if (File.Exists(binaryAbsolute))
      {
        File.Delete(binaryAbsolute);
      }
      if (basePathsIndex >= basePaths.Length - 1)
      {
        throw new Exception("Binary not found or failed to launch. Make sure that BrowserStackLocal is not already running.");
      }
      basePathsIndex++;
      binaryAbsolute = Path.Combine(basePaths[basePathsIndex], binaryName);
    }

    public void modifyBinaryPermission()
    {
      if (!IsWindows())
      {
        try
        {
          // Invoke chmod directly rather than through "bash -c": binaryAbsolute is
          // caller-controlled (the "binarypath" option), so interpolating it into a
          // shell command line let it break out into arbitrary shell syntax.
          ProcessStartInfo chmodStartInfo = new ProcessStartInfo("/bin/chmod")
          {
            UseShellExecute = false,
            CreateNoWindow = true
          };
          chmodStartInfo.ArgumentList.Add("0755");
          chmodStartInfo.ArgumentList.Add(this.binaryAbsolute);
          using (Process proc = Process.Start(chmodStartInfo))
          {
            proc.WaitForExit();
          }
        }
        catch
        {
          throw new Exception("Error in changing permission for file " + this.binaryAbsolute);
        }
      }
      else
      {
        DirectoryInfo dInfo = new DirectoryInfo(binaryAbsolute);
        DirectorySecurity dSecurity = dInfo.GetAccessControl();
        dSecurity.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.FullControl, InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit, PropagationFlags.NoPropagateInherit, AccessControlType.Allow));
        dInfo.SetAccessControl(dSecurity);
      }
    }

    protected virtual string fetchSourceUrl(string accessKey)
    {
      var url = "https://local.browserstack.com/binary/api/v1/endpoint";

      HttpClientHandler handler = new HttpClientHandler();
      if (!string.IsNullOrEmpty(proxyHost) && proxyPort > 0)
      {
        handler.Proxy = new WebProxy(proxyHost, proxyPort);
        handler.UseProxy = true;
      }

      using (var client = new HttpClient(handler))
      {
        var data = new Dictionary<string, object>
        {
            { "auth_token", accessKey }
        };

        if (isFallbackEnabled)
        {
          data["error_message"] = downloadFailureException.Message;
        }

        var jsonData = JsonConvert.SerializeObject(data);
        var content = new StringContent(jsonData, Encoding.UTF8, "application/json");

        client.DefaultRequestHeaders.Add("User-Agent", userAgent);
        if (isFallbackEnabled)
        {
            client.DefaultRequestHeaders.Add("X-Local-Fallback-Cloudflare", "true");
        }

        var response = client.PostAsync(url, content).Result;

        response.EnsureSuccessStatusCode();

        var responseString = response.Content.ReadAsStringAsync().Result;

        var jsonResponse = JObject.Parse(responseString);

        if (jsonResponse["error"] != null)
        {
          throw new Exception((string)jsonResponse["error"]);
        }
        
        sourceUrl = ValidateSourceUrl(jsonResponse["data"]?["endpoint"]?.ToString());
        return sourceUrl;
      }
    }

    // Each guard below covers a case the final host-equals check does not:
    //   - null/empty URL: skip a parse attempt and give a clear error.
    //   - Uri.TryCreate failure: malformed URL surfaces our own exception instead of leaving parsed null.
    //   - HTTPS check: allowlist matches host only; without this, http://browserstack.com would pass.
    //   - null/empty host: parsed.Host can be empty for some URL forms; give a clear error before reaching the allowlist loop.
    private static string ValidateSourceUrl(string url)
    {
      if (string.IsNullOrEmpty(url))
      {
        throw new Exception("Refusing binary download: empty source URL");
      }
      Uri parsed;
      if (!Uri.TryCreate(url, UriKind.Absolute, out parsed))
      {
        throw new Exception("Refusing binary download: malformed source URL");
      }
      if (!string.Equals(parsed.Scheme, "https", StringComparison.OrdinalIgnoreCase))
      {
        throw new Exception("Refusing binary download from non-HTTPS source URL");
      }
      string host = parsed.Host;
      if (string.IsNullOrEmpty(host))
      {
        throw new Exception("Refusing binary download: source URL has no host");
      }
      host = host.ToLowerInvariant();
      foreach (var allowed in AllowedDownloadHosts)
      {
        if (host.Equals(allowed)) return url;
      }
      foreach (var suffix in AllowedDownloadHostSuffixes)
      {
        if (host.EndsWith(suffix)) return url;
      }
      throw new Exception("Refusing binary download: host '" + host + "' is not in the allowed host list");
    }

    public void downloadBinary()
    {
      string binaryDirectory = Path.Combine(this.binaryAbsolute, "..");

      Directory.CreateDirectory(binaryDirectory);

      using (var client = new WebClient())
      {
        client.Headers.Add(HttpRequestHeader.UserAgent, userAgent);
        if (!string.IsNullOrEmpty(proxyHost) && proxyPort > 0)
        {
          client.Proxy = new WebProxy(proxyHost, proxyPort);
        }
        client.DownloadFile(sourceUrl + "/" + binaryName, this.binaryAbsolute);
      }

      if (!File.Exists(binaryAbsolute))
      {
        throw new Exception("Error accessing file " + binaryAbsolute);
      }

      modifyBinaryPermission();
    }

    // Pass the access key with the explicit --key flag (same as the Node and Java bindings)
    // rather than as a bare positional argument. The binary and its log/telemetry sanitizers
    // recognise --key and mask its value; a bare positional key is not recognised as a secret.
    // --key and the key are separate argv elements: the --key=VALUE form is not masked.
    protected List<string> BuildRunArguments(string accessKey, string folder, string processType)
    {
      List<string> arguments = new List<string> { "-d", processType, "--key", accessKey };
      if (folder != null && folder.Trim().Length != 0)
      {
        arguments.Add("-f");
        arguments.Add(folder);
      }
      arguments.AddRange(binaryArguments);
      return arguments;
    }

    public virtual void Run(string accessKey, string folder, string logFilePath, string processType)
    {
      List<string> arguments = BuildRunArguments(accessKey, folder, processType);
      if (!File.Exists(binaryAbsolute))
      {
        downloadBinary();
      }

      if (process != null)
      {
        process.Close();
      }

      if (processType.ToLower().Contains("start") && File.Exists(logFilePath))
      {
        File.WriteAllText(logFilePath, string.Empty);
      }
      RunProcess(arguments, processType);
    }

    private void RunProcess(List<string> arguments, string processType)
    {
      // ArgumentList passes each element to the child process as its own argv entry, so a
      // value containing whitespace can never shift argument boundaries into extra flags.
      ProcessStartInfo processStartInfo = new ProcessStartInfo()
      {
        FileName = binaryAbsolute,
        CreateNoWindow = true,
        WindowStyle = ProcessWindowStyle.Hidden,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        RedirectStandardInput = true,
        UseShellExecute = false
      };
      foreach (string argument in arguments)
      {
        processStartInfo.ArgumentList.Add(argument);
      }

      process = new Process();
      process.StartInfo = processStartInfo;
      process.EnableRaisingEvents = true;
      DataReceivedEventHandler o = new DataReceivedEventHandler((s, e) =>
      {
        if (e.Data != null)
        {
          JObject binaryOutput = null;
          try
          {
            binaryOutput = JObject.Parse(e.Data);
          }
          catch (Exception)
          {
            SetTunnelState(LocalState.Error);
            throw new Exception($"Error while parsing JSON {e.Data}");
          }

          JToken connectionState = binaryOutput.GetValue("state");
          if (connectionState != null)
          {
            if (connectionState.ToString().ToLower().Equals("connected"))
            {
              SetTunnelState(LocalState.Connected);
            }
            else if (connectionState.ToString().ToLower().Equals("disconnected"))
            {
              SetTunnelState(LocalState.Disconnected);
              throw new Exception("Error while executing BrowserStackLocal " + processType + " " + e.Data);
            }
            else
            {
              SetTunnelState(LocalState.Error);
              throw new Exception("Error while executing BrowserStackLocal " + processType + " " + e.Data);
            }
          }
          else
          {
            JToken message = binaryOutput.GetValue("message");
            if (message != null && message.Type == JTokenType.String && message.ToString() == "BrowserStackLocal stopped successfully")
            {
              SetTunnelState(LocalState.Disconnected);
            }
          }
        }
      });

      process.OutputDataReceived += o;
      process.ErrorDataReceived += o;
      process.Exited += ((s, e) =>
      {
        process = null;
      });

      process.Start();

      process.BeginOutputReadLine();
      process.BeginErrorReadLine();

      SetTunnelState(LocalState.Connecting);
      AppDomain.CurrentDomain.ProcessExit += new EventHandler((s, e) =>
      {
        Kill();
      });

      process.WaitForExit();
    }

    private void SetTunnelState(LocalState newState)
    {
      localState = newState;
    }

    public bool IsConnected()
    {
      return (localState == LocalState.Connected);
    }

    public void Kill()
    {
      if (process != null)
      {
        process.Close();
        process.Kill();
        process = null;
        SetTunnelState(LocalState.Disconnected);
      }
    }

    public void Dispose()
    {
      if (process != null)
      {
        Kill();
      }
    }
  }
}
