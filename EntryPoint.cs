using System.Runtime.InteropServices;
using RecuperadorDisco.Gui;

namespace RecuperadorDisco;

/// <summary>
/// Ponto de entrada único. Sem argumentos abre a interface gráfica (WPF); com "--cli" (ou "/cli")
/// abre o modo console de antes, numa janela de console própria, para testes e automação.
/// </summary>
public static class EntryPoint
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    [STAThread]
    public static int Main(string[] args)
    {
        bool cli = args.Any(a => a.Equals("--cli", StringComparison.OrdinalIgnoreCase) ||
                                 a.Equals("/cli", StringComparison.OrdinalIgnoreCase));
        if (cli)
        {
            AllocConsole(); // o executável é WinExe: o console precisa ser criado antes do primeiro uso
            return Program.RunConsole();
        }

        var app = new App();
        int code = app.Run(new MainWindow());
        // Encerra de fato: nenhuma tarefa de leitura em segundo plano pode manter o processo (e a unidade) presos.
        Environment.Exit(code);
        return code;
    }
}
