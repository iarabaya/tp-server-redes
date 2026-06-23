using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace TrabajoRedesServer
{
    internal class Program
    {
        private static readonly ReaderWriterLockSlim _logLock = new ReaderWriterLockSlim();

        private static int _port;
        private static string _carpetaArchivos = "";

        static void Main(string[] args)
        {
            // config
            var config = CargarConfiguracion();
            _port = config.GetProperty("puerto").GetInt32();
            _carpetaArchivos = Path.GetFullPath(config.GetProperty("carpetaArchivos").GetString()!);

            Console.WriteLine($"Servidor iniciado en http://localhost:{_port}/");
            Console.WriteLine($"Sirviendo archivos desde: {_carpetaArchivos}");


            // escuchamos conexiones entrantes desde el puerto configurado
            var listener = new TcpListener(IPAddress.Any, _port);
            listener.Start();

            // aceptamos conexiones de forma indefinida.
            while (true)
            {
                try
                {
                    TcpClient client = listener.AcceptTcpClient();

                    Thread clientThread = new Thread(() => HandleClient(client));
                    clientThread.Start();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error al aceptar cliente: {ex.Message}");
                }
            }
        }


        static void HandleClient(TcpClient client)
        {
            try
            {  
                using (client)
                using (var stream = client.GetStream())
                {
                    // Timeout de 5 segundos para evitar que un cliente que no envía datos mantenga el hilo ocupado indefinidamente
                    stream.ReadTimeout = 5000;

                    // Procesamos la request http
                    var buffer = new byte[8192];
                    int bytesLeidos = stream.Read(buffer, 0, buffer.Length);
                    if (bytesLeidos == 0) return;


                    string requestCompleto = Encoding.UTF8.GetString(buffer, 0, bytesLeidos);
                    var solicitud = ParsearSolicitud(requestCompleto);

                    // Obtenemos la IP del cliente desde el endpoint del socket para el log
                    string ipOrigen = ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString();
                    GuardarLog(solicitud, ipOrigen);


                    byte[] respuesta = PrepararRespuesta(solicitud, stream);
                    if (respuesta.Length > 0)
                        stream.Write(respuesta, 0, respuesta.Length);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error atendiendo cliente: {ex.Message}");
            }
        }

        // Procesamiento de la solicitud HTTP por componentes
        static ClientRequest ParsearSolicitud(string raw)
        {
            // Separamos por líneas
            var lineas = raw.Split("\r\n");

            // metodo y url
            var lineaPrincipal = lineas[0].Split(' ');
            string metodo = lineaPrincipal[0];
            string urlCompleta = lineaPrincipal.Length > 1 ? lineaPrincipal[1] : "/";

            // query params
            var urlParts = urlCompleta.Split('?', 2);
            string ruta = urlParts[0];
            string queryString = urlParts.Length > 1 ? urlParts[1] : "";
            var parametros = new Dictionary<string, string>();

            if (!string.IsNullOrEmpty(queryString))
            {
                foreach (var par in queryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var partes = par.Split('=', 2);
                    string clave = Uri.UnescapeDataString(partes[0]);
                    string valor = partes.Length > 1 ? Uri.UnescapeDataString(partes[1]) : "";
                    parametros[clave] = valor;
                }
            }

            // parseo de Heaeder
            // Content-Type, Accept-Encoding, Content-Length
            var headers = new Dictionary<string, string>();
            int i = 1;
            while (i < lineas.Length && !string.IsNullOrEmpty(lineas[i]))
            {
                var partes = lineas[i].Split(':', 2);
                if (partes.Length == 2)
                {
                    string key = partes[0].Trim().ToLowerInvariant();
                    string val = partes[1].Trim();
                    headers[key] = val;
                }

                i++;
            }

            // body en solicitudes POST (contiene los datos enviados)
            string body = "";
            if (i + 1 < lineas.Length)
            {
                body = string.Join("\r\n", lineas[(i + 1)..]);
            }

            return new ClientRequest(metodo, ruta, parametros, headers, body);
        }


        static byte[] PrepararRespuesta(ClientRequest clientRequest, NetworkStream stream)
        {
            // metodos permitidos
            if (clientRequest.Method != "GET" && clientRequest.Method != "POST")
            {
                return ConstruirRespuesta(405, "Method Not Allowed",
                    Encoding.UTF8.GetBytes("<h1>405 - Método no permitido</h1>"),
                    "text/html", false);
            }

                if (clientRequest.Method == "POST")
            {
                string bodyRespuesta = "<h1>POST recibido</h1><p>Datos almacenados correctamente.</p>";
                return ConstruirRespuesta(200, "OK",
                    Encoding.UTF8.GetBytes(bodyRespuesta),
                    "text/html", clientRequest.AcceptsGzip());
            }

            // fallback de index por defecto si no se especifica ruta
            string rutaArchivo = clientRequest.UrlPath == "/" ? "/index.html" : clientRequest.UrlPath;
            rutaArchivo = rutaArchivo.TrimStart('/');
            string pathCompleto = Path.GetFullPath(Path.Combine(_carpetaArchivos, rutaArchivo));

            // no permitido acceder fuera de la carpeta raiz
            if (!pathCompleto.StartsWith(_carpetaArchivos))
            {
                return ConstruirRespuesta(403, "Forbidden",
                    Encoding.UTF8.GetBytes("<h1>403 - Acceso denegado</h1>"),
                    "text/html", false);
            }

            // 404 cuando inexistente
            if (!File.Exists(pathCompleto))
            {
                string path404 = Path.Combine(_carpetaArchivos, "404.html");
                byte[] contenido404 = File.Exists(path404)
                    ? File.ReadAllBytes(path404)
                    : Encoding.UTF8.GetBytes("<h1>404 - No encontrado</h1>");
                return ConstruirRespuesta(404, "Not Found", contenido404,
                    "text/html", clientRequest.AcceptsGzip());
            }


            // Archivo encontrado: lo leemos y lo devolvemos con su Content-Type correspondiente
            byte[] contenidoArchivo = File.ReadAllBytes(pathCompleto);
            string contentType = ObtenerContentType(pathCompleto);
            return ConstruirRespuesta(200, "OK", contenidoArchivo,
                contentType, clientRequest.AcceptsGzip());
        }



        static byte[] ConstruirRespuesta(int codigo, string estado, byte[] body, string contentType, bool usarGzip)
        {
            byte[] cuerpoFinal = body;
            string encodingHeader = "";

            // Compresión GZip
            if (usarGzip)
            {
                using var memoryStream = new MemoryStream();
                using (var gzStream = new GZipStream(memoryStream, CompressionMode.Compress))
                {
                    gzStream.Write(body, 0, body.Length);
                }
                cuerpoFinal = memoryStream.ToArray();
                encodingHeader = "Content-Encoding: gzip\r\n";
            }


            string headers = $"HTTP/1.1 {codigo} {estado}\r\n" +
                              $"Content-Type: {contentType}; charset=UTF-8\r\n" +
                              $"Content-Length: {cuerpoFinal.Length}\r\n" +
                              encodingHeader +
                              "Connection: close\r\n" +
                              "\r\n";

            // Concatenamos headers + body en un solo array de bytes para enviar por el socket
            byte[] headerBytes = Encoding.UTF8.GetBytes(headers);
            byte[] respuesta = new byte[headerBytes.Length + cuerpoFinal.Length];
            headerBytes.CopyTo(respuesta, 0);
            cuerpoFinal.CopyTo(respuesta, headerBytes.Length);
            return respuesta;
        }


        // Content-Type segun tipo de archivo 
        static string ObtenerContentType(string path)
        {
            return Path.GetExtension(path).ToLower() switch
            {
              ".html" or ".htm" => "text/html",
              ".css" => "text/css",
              ".js" => "application/javascript",
              ".json" => "application/json",
              ".png" => "image/png",
              ".txt" => "text/plain",
              ".pdf" => "application/pdf",
              _ => throw new NotImplementedException()
            };
        }


        // Guarda el log de la solicitud en un archivo diario.
        static void GuardarLog(ClientRequest clientRequest, string ip)
        {
            string carpetaLogs = Path.Combine(Directory.GetCurrentDirectory(), "logs");
            Directory.CreateDirectory(carpetaLogs);

            // se crea un archivo de log por día: log_2026-06-22.txt
            string archivo = Path.Combine(carpetaLogs, $"log_{DateTime.Now:yyyy-MM-dd}.txt");

            // formateamos la línea de log con todos los datos de la solicitud
            string linea = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ip} {clientRequest.Method} {clientRequest.UrlPath}";

            if (clientRequest.UrlParams.Count > 0)
                linea += $" ?{string.Join("&", clientRequest.UrlParams.Select(p => $"{p.Key}={p.Value}"))}";

            if (clientRequest.Method == "POST" && !string.IsNullOrEmpty(clientRequest.Body))
                linea += $" BODY: {clientRequest.Body.Replace("\r", "").Replace("\n", "")}";

            // un solo hilo de escritura a la vez
            _logLock.EnterWriteLock();
            try
            {
                File.AppendAllText(archivo, linea + "\n");
            }
            finally
            {
                _logLock.ExitWriteLock();
            }
        }

        // Lee la configuración del servidor desde config.json.
        // Si no existe el archivo, usa valores por defecto (puerto 8080, carpeta root).
        static JsonElement CargarConfiguracion()
        {
            string path = "config.json";
            if (!File.Exists(path))
            {
                Console.WriteLine("No se encontró config.json, usando valores por defecto.");
                var config = new { puerto = 8080, carpetaArchivos = "root" };
                string defaultConfig = JsonSerializer.Serialize(config);
                return JsonDocument.Parse(defaultConfig).RootElement;
            }
            string json = File.ReadAllText(path);
            return JsonDocument.Parse(json).RootElement;
        }
    }

    // Clase que representa una solicitud HTTP ya parseada.
    class ClientRequest(
        string method,
        string urlPath,
        Dictionary<string, string> urlParams,
        Dictionary<string, string> headers,
        string body)
  {
    public string Method { get; } = method;
    public string UrlPath { get; } = urlPath;
    public Dictionary<string, string> UrlParams { get; } = urlParams;
    public Dictionary<string, string> Headers { get; } = headers;
    public string Body { get; } = body;


    public bool AcceptsGzip()
        {
            return Headers.TryGetValue("accept-encoding", out var val)
                && val.Contains("gzip", StringComparison.OrdinalIgnoreCase);
        }
    }
}
