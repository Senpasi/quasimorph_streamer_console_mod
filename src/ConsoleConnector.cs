using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace ConsoleIntegration
{

    public class NullLogger : IConsoleLogger
    {
        public void Msg(string msg) { }
        public void Warning(string msg) { }
        public void Error(string msg) { }
    }

    public class ConsoleConnector : IDisposable
    {
        private const string DEFAULT_READ_PIPE = "game-event-pipe";
        private const string DEFAULT_WRITE_PIPE = "game-event-pipe-response";
        private const int MAX_QUEUE_SIZE = 100;

        private readonly string readPipeName;
        private readonly string writePipeName;

        private Thread readThread;
        private Thread writeThread;
        private volatile bool isRunning = false;

        private CancellationTokenSource cts = new();

        private readonly ConcurrentQueue<string> sendQueue = new();
        private readonly ConcurrentQueue<string> receiveQueue = new();

        private readonly IConsoleLogger logger;

        public ConsoleConnector(string readPipe = DEFAULT_READ_PIPE, string writePipe = DEFAULT_WRITE_PIPE, IConsoleLogger logger = null)
        {
            this.readPipeName = readPipe;
            this.writePipeName = writePipe;
            this.logger = logger ?? new NullLogger();
        }

        public void Start()
        {
            if (isRunning) return;
            isRunning = true;

            readThread = new Thread(ReadLoop) { IsBackground = true };
            writeThread = new Thread(WriteLoop) { IsBackground = true };

            readThread.Start();
            writeThread.Start();

            logger.Msg($"ConsoleConnector started. Listening on \\\\.\\pipe\\{readPipeName}");
        }

        public void Stop()
        {
            if (!isRunning) return;
            isRunning = false;
            logger.Msg("ConsoleConnector stopping...");

            readThread?.Join();
            writeThread?.Join();
        }

        private void ReadLoop()
        {
            while (isRunning)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        readPipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    var task = server.WaitForConnectionAsync(cts.Token);
                    while (!task.IsCompleted && isRunning)
                    {
                        Thread.Sleep(10);
                    }

                    if (!isRunning)
                    {
                        cts.Cancel();
                        try { server.Disconnect(); } catch { }
                        return;
                    }

                    if (server.IsConnected)
                    {
                        var buffer = new byte[65536];
                        using var ms = new MemoryStream();

                        while (isRunning && server.IsConnected)
                        {
                            int bytesRead;
                            try
                            {
                                bytesRead = server.Read(buffer, 0, buffer.Length);
                            }
                            catch (IOException)
                            {
                                break; // соединение разорвано
                            }

                            if (bytesRead == 0) continue;

                            // Пишем в MemoryStream
                            ms.Write(buffer, 0, bytesRead);

                            // Если нет больше данных — обрабатываем весь буфер
                            if (server.CanRead && server.ReadByte() == -1)
                            {
                                // Нет немедленных данных — считаем пакет завершённым
                                var data = ms.ToArray();
                                ms.SetLength(0); // сброс для следующего пакета

                                string message = System.Text.Encoding.UTF8.GetString(data).Trim();
                                if (!string.IsNullOrEmpty(message))
                                {
                                    if (receiveQueue.Count >= MAX_QUEUE_SIZE)
                                        receiveQueue.TryDequeue(out _);

                                    // ВАЖНО: этот поток (пайп-тред) НИКОГДА не вызывает игровой код
                                    // и не трогает Unity API. Сообщение лишь кладётся в
                                    // потокобезопасную очередь; вся обработка выполняется на
                                    // main-потоке (см. Plugin.PumpIncomingEvents).
                                    receiveQueue.Enqueue(message);
                                }
                            }
                        }

                        ms.Dispose();
                    }
                }
                catch (OperationCanceledException)
                {
                    logger.Msg("Pipe connection wait cancelled.");
                }
                catch (IOException ex) when (isRunning)
                {
                    logger.Error($"Pipe IO error: {ex.Message}");
                }
                catch (Exception ex) when (isRunning)
                {
                    logger.Error($"Unexpected error in ReadLoop: {ex.Message}");
                }

                if (isRunning)
                    Thread.Sleep(100);
            }
        }

        private void WriteLoop()
        {
            while (isRunning)
            {
                if (!sendQueue.TryDequeue(out string message))
                {
                    Thread.Sleep(10);
                    continue;
                }

                try
                {
                    using var client = new NamedPipeClientStream(".", writePipeName, PipeDirection.Out);
                    client.Connect(5000);

                    using var writer = new StreamWriter(client) { AutoFlush = true };
                    writer.WriteLine(message);
                }
                catch (Exception ex) when (ex is TimeoutException || ex is IOException)
                {
                    logger.Warning($"Failed to write to pipe: {ex.Message}");
                    Thread.Sleep(500);
                }
                catch (Exception ex)
                {
                    logger.Error($"Unexpected error in WriteLoop: {ex.Message}");
                }
            }
        }

        public void SendResponse(string message)
        {
            if (sendQueue.Count >= MAX_QUEUE_SIZE)
                sendQueue.TryDequeue(out _);
            sendQueue.Enqueue(message);
        }

        /// <summary>
        /// Потокобезопасно извлекает одно входящее сообщение из очереди, накопленной пайп-тредом.
        /// Вызывается с main-потока, чтобы перенести обработку событий в главный поток.
        /// </summary>
        public bool TryReceiveMessage(out string message) => receiveQueue.TryDequeue(out message);

        public void Dispose()
        {
            Stop();
        }
    }
}