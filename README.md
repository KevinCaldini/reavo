<p align="center"><img src="docs/reavo.png" width="96" alt="Reavo"></p>

<h1 align="center">Reavo</h1>
<p align="center">Recupera arquivos apagados de pendrives, cartões de memória e HDs em <b>FAT32</b> e <b>NTFS</b>, no Windows 10 e 11. A unidade de origem é aberta somente para leitura.</p>

<p align="center"><img src="docs/telas/resultados.jpg" width="900" alt="Reavo: arquivos encontrados, com prévia e situação de cada um"></p>

## Telas

<table>
<tr>
<td width="50%"><img src="docs/telas/inicio.jpg" alt="Escolher a unidade e o tipo de análise"><br><b>Início</b>: escolha a unidade e o tipo de análise.</td>
<td width="50%"><img src="docs/telas/varredura.jpg" alt="Varredura profunda"><br><b>Varredura profunda</b>: acha fotos, vídeos, PDFs e documentos pela assinatura.</td>
</tr>
<tr>
<td width="50%"><img src="docs/telas/destino.jpg" alt="Aviso de destino na mesma partição"><br><b>Destino seguro</b>: avisa quando a pasta fica no mesmo disco da origem.</td>
<td width="50%"><img src="docs/telas/relatorio.jpg" alt="Resultado da recuperação"><br><b>Resultado</b>: contagem exata e o que aconteceu com cada arquivo.</td>
</tr>
</table>

<sub>Imagens com dados fictícios.</sub>

## Segurança em primeiro lugar
- **A unidade de origem é aberta somente para leitura.** O Reavo nunca grava nada nela.
- Antes de gravar, ele verifica em qual disco físico fica o destino.
  - Destino em outro disco: seguro.
  - Mesma partição: aviso forte e confirmação por frase.
  - Mesmo disco, outra partição: aviso.
- Avisa quando o destino fica dentro do OneDrive, para os arquivos recuperados não irem para a nuvem sem querer.
- Se você cancelar ou der erro, o arquivo pela metade é apagado do destino.

## Recuperação
- **FAT32: análise rápida do índice.**
  - Lê as pastas e reconstrói a parte alta do cluster (FstClusHI) de arquivos e pastas apagados.
  - Confere a assinatura de cada arquivo.
- **Varredura profunda:**
  - Acha pastas órfãs.
  - Encontra fotos, vídeos, PDFs e documentos pela assinatura nos clusters livres ou na área inteira.
- **NTFS:** lê a MFT e recupera arquivos fragmentados, residentes e esparsos.
- **Lote com contagem exata:** Selecionados, Gravados, Validados por assinatura, Ignorados/colisões, Divergentes e Falhas.
  - Cada arquivo marcado termina com um resultado.
  - Um relatório `.txt` fica na pasta de destino.
- **Nome repetido:** renomear (`foto_1.jpg`) ou pular, sempre registrado no relatório.
- **Recriar as pastas de origem**, para arquivos de pastas diferentes com o mesmo nome não se misturarem.

## Interface
- Visual do Windows 11, com Mica, tema claro, escuro ou automático, e fonte Segoe UI Variable.
- Texto nítido em 100%, 125%, 150% e acima (DPI por monitor).
- Lista rápida mesmo com milhares de arquivos, com rolagem suave e barra fina que não trava ao arrastar.
- Hover e foco com transições suaves, e selos de situação em tons pastel.
- Prévia de fotos e de vídeos curtos no painel de detalhes, sem som e em loop.
  - A prévia de vídeo só é ligada se a pasta temporária ficar em outra partição que não a de origem.
- Confirmação ao fechar com uma análise ou recuperação em andamento, ou com resultados na tela.

## Como usar
1. Baixe o `Reavo-Setup-0.1.0.exe` na página de [Releases](https://github.com/KevinCaldini/reavo/releases) e instale. O Reavo fica no menu Iniciar e pode ser desinstalado em Configurações → Aplicativos.
2. Abra o Reavo e confirme o pedido de administrador. O Windows exige isso para ler a unidade diretamente.
3. Escolha a unidade e o tipo de análise e clique em **Analisar**.
4. Marque os arquivos, escolha uma pasta em **outro disco** e clique em **Recuperar**.

Modo console: `Reavo.exe --cli`, na pasta de instalação.

## Requisitos
- Windows 10 ou 11, 64 bits.
- Permissão de administrador.

## Compilar
Requer o .NET 8 SDK no Windows.

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

O projeto se chama `RecuperadorDisco` internamente. O executável gerado (`RecuperadorDisco.exe`) é distribuído como `Reavo.exe`.

## Licença

[MIT](LICENSE)
