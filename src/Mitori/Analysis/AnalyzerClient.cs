using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mitori.Infrastructure;
using Mitori.Protocol;
using StreamJsonRpc;
using static Mitori.Localization.Text;

namespace Mitori.Analysis
{
    /// <summary>
    /// 解析サーバー (Mitori.Analyzer.exe) を子プロセスとして起動し、IAnalyzerService として呼べるようにする。
    /// </summary>
    /// <remarks>
    /// サーバーは最初に必要になったときに起動する。落ちていたら次の呼び出しで起動し直すので、
    /// libclang がクラッシュしても「もう一度押せば動く」状態に戻る。
    /// 通信路は名前付きパイプ（理由は Mitori.Analyzer の Program.cs を参照）。
    /// </remarks>
    internal sealed class AnalyzerClient : IDisposable
    {
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

        private readonly string executablePath;
        private readonly MitoriOutputPane output;
        private readonly SemaphoreSlim connectLock = new SemaphoreSlim(1, 1);
        private Connection? connection;

        public AnalyzerClient(string executablePath, MitoriOutputPane output)
        {
            this.executablePath = executablePath;
            this.output = output;
        }

        /// <summary>VSIX の中の Analyzer\Mitori.Analyzer.exe。</summary>
        public static string DefaultExecutablePath =>
            Path.Combine(
                Path.GetDirectoryName(typeof(AnalyzerClient).Assembly.Location) ?? "",
                "Analyzer",
                "Mitori.Analyzer.exe");

        public async Task<IAnalyzerService> GetServiceAsync(CancellationToken cancellationToken)
        {
            await connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (connection is { IsAlive: true })
                {
                    return connection.Service;
                }

                connection?.Dispose();
                connection = null;
                connection = await StartAsync(cancellationToken).ConfigureAwait(false);
                return connection.Service;
            }
            finally
            {
                connectLock.Release();
            }
        }

        public void Dispose()
        {
            connection?.Dispose();
            connection = null;
            connectLock.Dispose();
        }

        private async Task<Connection> StartAsync(CancellationToken cancellationToken)
        {
            if (!File.Exists(executablePath))
            {
                throw new FileNotFoundException(L("解析サーバーが見つかりません。"), executablePath);
            }

            // 毎回違う名前にする（VS を 2 つ起動しても混ざらないように）。
            var pipeName = "Mitori.Analyzer." + Guid.NewGuid().ToString("N");
            var pipe = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

            Process? process = null;
            try
            {
                var startInfo = new ProcessStartInfo(executablePath, "--pipe " + pipeName)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = Path.GetDirectoryName(executablePath),
                };

                // 解析の結果の文も、VS 側と同じ言葉にする。
                startInfo.EnvironmentVariables[EnvironmentVariable] = Language;

                process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException(L("解析サーバーを起動できませんでした。"));

                // サーバーのログを出力ウィンドウに流す。
                process.OutputDataReceived += ForwardLog;
                process.ErrorDataReceived += ForwardLog;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                await WaitForConnectionAsync(pipe, process, cancellationToken).ConfigureAwait(false);

                var rpc = new JsonRpc(pipe);
                var service = rpc.Attach<IAnalyzerService>();
                rpc.Disconnected += (_, e) => output.WriteLine(F($"解析サーバーとの接続が切れました: {e.Reason} {e.Description}"));
                rpc.StartListening();

                return new Connection(process, rpc, service);
            }
            catch
            {
                pipe.Dispose();
                KillQuietly(process);
                process?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 解析サーバーが起動直後に終わったときの説明。
        /// .NET のランタイムが無いと、exe の入口（apphost）が 0x800080xx の終了コードで終わる。
        /// </summary>
        internal static string DescribeEarlyExit(int exitCode)
        {
            if (((uint)exitCode & 0xFFFFFF00u) == 0x80008000u)
            {
                return F($"解析サーバーを動かすには .NET 10 のランタイムが要ります。https://dotnet.microsoft.com/download/dotnet/10.0 から「.NET Runtime 10」（x64）を入れて、Visual Studio を起動し直してください。（終了コード 0x{exitCode:X8}）");
            }

            return F($"解析サーバーが起動直後に終了しました（終了コード {exitCode}）。出力ウィンドウの Mitori のログを確認してください。");
        }

        /// <summary>
        /// サーバーがパイプにつないでくるのを待つ。サーバーが起動直後に落ちた場合や、時間切れの場合は例外にする。
        /// </summary>
        private static async Task WaitForConnectionAsync(NamedPipeServerStream pipe, Process process, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);

            var connect = pipe.WaitForConnectionAsync(timeout.Token);
            while (!connect.IsCompleted)
            {
                if (process.HasExited)
                {
                    throw new InvalidOperationException(DescribeEarlyExit(process.ExitCode));
                }

                await Task.WhenAny(connect, Task.Delay(100, CancellationToken.None)).ConfigureAwait(false);
            }

            try
            {
                await connect.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(L("解析サーバーが時間内に接続してきませんでした。"));
            }
        }

        private void ForwardLog(object sender, DataReceivedEventArgs e)
        {
            if (e.Data is not null)
            {
                output.WriteLine("[analyzer] " + e.Data);
            }
        }

        private static void KillQuietly(Process? process)
        {
            try
            {
                if (process is { HasExited: false })
                {
                    process.Kill();
                }
            }
            catch (InvalidOperationException)
            {
                // すでに終了していた。
            }
        }

        private sealed class Connection : IDisposable
        {
            private readonly Process process;
            private readonly JsonRpc rpc;

            public Connection(Process process, JsonRpc rpc, IAnalyzerService service)
            {
                this.process = process;
                this.rpc = rpc;
                Service = service;
            }

            public IAnalyzerService Service { get; }

            public bool IsAlive => !process.HasExited && !rpc.IsDisposed;

            public void Dispose()
            {
                // rpc を閉じるとパイプも閉じ、サーバーは自分で終了する。念のため強制終了もしておく。
                rpc.Dispose();
                KillQuietly(process);
                process.Dispose();
            }
        }
    }
}
