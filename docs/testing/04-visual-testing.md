# 04 — Testes visuais automatizados

A camada de testes visuais da Smoke Engine funciona em duas camadas independentes:

1. **Comparação portátil (sem GPU)** — compara buffers `RGBA8` puros com dimensões, formato, espaço de cor e orientação explícitos, valida integridade PNG (incluindo CRC-32, `IEND` e rejeição de bytes extras) e gera `actual.png`, `diff.png` e `visual.json`.
2. **Captura real opt-in em Vulkan** — usa `IFrameCapture` sobre a apresentação Vulkan real (`VulkanViewportRenderer`), aguarda o carregamento terminar, aquece frames com o checkpoint lógico congelado, confirma submissão e conclusão da fence de GPU sem bloquear o próximo frame, salva atomicamente e re-decodifica a imagem para verificar dimensões e integridade.

## Sem dependências externas extras

- Não usa `System.Drawing` (compatível com Linux/macOS/Windows e Native AOT).
- Reutiliza `PngImageWriter` (`Smoke.Graphics.Abstractions`) e `PngImageDecoder` (`Smoke.Assets`), ambos BCL-only.
- `VisualPngCodec` adiciona validação estrutural estrita (assinatura, primeiro chunk `IHDR`, CRC-32 por chunk, `IEND` vazio e sem bytes extras após `IEND`) antes da decodificação.
- Toda a suíte fica em `tests/Integration/Smoke.Platform.Tests/VisualTesting/` para manter ferramentas de teste fora de assemblies publicados do jogo.

## Conversão do readback para PNG e comparação

1. No Vulkan (`VulkanFrameReadback`), `vkCmdCopyImageToBuffer` copia a swapchain (`PresentSrcKhr -> TransferSrcOptimal -> PresentSrcKhr`) para um buffer host-visible/host-coherent.
2. Quando o formato da swapchain é `B8G8R8A8Srgb` ou `B8G8R8A8Unorm`, os canais R e B são trocados na leitura para produzir `RGBA8` linearmente empacotado, orientação `TopDown`.
3. O espaço de cor acompanha o formato: `Srgb` para `*Srgb` e `Linear` para `*Unorm`. Não há conversão implícita nem redimensionamento automático.
4. `PngImageWriter` grava PNG não entrelaçado 8-bit `RGBA` em ordem `TopDown`. `VisualPngCodec.Decode` decodifica de volta para `RGBA8` `TopDown` com os mesmos valores exatos por canal (`0..255`).

## Métrica transparente, máscaras e igualdade nos limites

- Para cada pixel não mascarado, calcula-se o maior erro absoluto entre canais comparados (`0..255`):
  - `AlphaMode = Compare`: `max(|dR|, |dG|, |dB|, |dA|)`
  - `AlphaMode = Ignore`: `max(|dR|, |dG|, |dB|)`
- Um pixel é **divergente** quando `maxDiff > ChannelTolerance` (igualdade passa).
- A comparação **falha** quando `divergentFraction > MaxDivergentFraction` (igualdade passa).
- Relatório inclui `totalPixels`, `maskedPixels`, `validPixels`, `divergentPixels`, `divergentFraction`, `maxChannelError`, `meanChannelError` e `diffBounds` (`x`, `y`, `width`, `height` ou `null`).
- Máscaras retangulares exigem `Reason` não vazio, coordenadas válidas dentro dos limites da imagem e união sem dupla contagem. Máscara cobrindo toda a imagem é rejeitada.

## Contrato de interoperabilidade v1 e artefatos

Cada execução recebe um diretório exclusivo e grava em `<run>/<scenario>/<checkpoint>/visual/`:

- `actual.png` — imagem capturada/avaliada.
- `diff.png` — mapa de diferenças (fundo esmaecido, máscaras em azul-acinzentado, divergências destacadas).
- `visual.json` — relatório UTF-8 sem reflexão contendo `schemaVersion: 1`, `kind: "visual"`, `scenario`, `checkpoint`, `frameIndex`, `simulationStep`, `presentedFrameIndex`, `status` (`passed`, `failed`, `skipped`, `error`), `issues`, `mode`, `view`, `capture`, `reference`, `tolerances`, `metrics` e `artifacts` com caminhos relativos portáteis (`/`).

Códigos estáveis de problema:

- `VISUAL_REFERENCE_MISSING` — referência ausente (a primeira execução nunca se auto-aprova).
- `VISUAL_REGRESSION` — divergência acima do limite.
- `VISUAL_DIMENSION_MISMATCH` / `VISUAL_COLOR_SPACE_MISMATCH` / `VISUAL_ORIENTATION_MISMATCH` / `VISUAL_FORMAT_MISMATCH` — referência incompatível.
- `VISUAL_INVALID_PNG` / `VISUAL_INVALID_CONFIG` — arquivo corrompido ou parâmetros/máscaras inválidos.
- `VISUAL_CAPTURE_UNSUPPORTED` / `VISUAL_CAPTURE_TIMEOUT` / `VISUAL_CAPTURE_CANCELLED` / `VISUAL_CAPTURE_RESIZED` / `VISUAL_CAPTURE_DISPOSED` / `VISUAL_STALE_OUTPUT_FILE` / `VISUAL_OUTPUT_INVALID` / `VISUAL_WRITE_FAILED` / `VISUAL_HARDWARE_UNAVAILABLE` — falhas de captura ou infraestrutura.

## Referências por configuração e promoção explícita

As referências são separadas por `profileKey` sanitizado (`<backend>-<preset>-<width>x<height>`, ex.: `vulkan-high-640x360`).

1. Gere candidatos em um diretório temporário fora do Git.
2. Revise `actual.png` e `visual.json` (`mode: "candidate"`).
3. Promova explicitamente usando `VisualReferenceStore.PromoteCandidate(candidatePngPath, approvedReferencePath, overwriteApproved)`. A função valida o PNG antes de copiar e recusa sobrescrever referência aprovada sem `overwriteApproved: true`.

Não versione artefatos temporários nem PNGs grandes desnecessários.

## Comandos separados

### 1. Suíte portátil (sem GPU)

```sh
dotnet test tests/Integration/Smoke.Platform.Tests/Smoke.Platform.Tests.csproj -c Release --filter "Category=VisualPortable"
```

### 2. Geração de candidatos (Vulkan real)

```powershell
$env:SMOKE_VISUAL_MODE = "candidate"
$env:SMOKE_VISUAL_RUN_DIR = "$env:TEMP\smoke-visual-candidates"
$env:SMOKE_VISUAL_REQUIRE_VULKAN = "1"
dotnet test tests/Integration/Smoke.Platform.Tests/Smoke.Platform.Tests.csproj -c Release --filter "Category=VisualCandidate"
Remove-Item Env:SMOKE_VISUAL_MODE, Env:SMOKE_VISUAL_RUN_DIR, Env:SMOKE_VISUAL_REQUIRE_VULKAN -ErrorAction SilentlyContinue
```

### 3. Validação Vulkan real

Modo opcional (faz `skip` real quando não há GPU/Vulkan compatível):

```sh
dotnet test tests/Integration/Smoke.Platform.Tests/Smoke.Platform.Tests.csproj -c Release --filter "Category=VisualVulkan"
```

Modo obrigatório (falha explicitamente se o hardware/capacidade estiver ausente):

```powershell
$env:SMOKE_VISUAL_REQUIRE_VULKAN = "1"
dotnet test tests/Integration/Smoke.Platform.Tests/Smoke.Platform.Tests.csproj -c Release --filter "Category=VisualVulkan"
Remove-Item Env:SMOKE_VISUAL_REQUIRE_VULKAN -ErrorAction SilentlyContinue
```

## Cena assimétrica e estabilização temporal

`VisualBeaconFlightScene` implementa o cenário sintético `beacon-flight` (`ship` em `(0,2,0)` avançando em `-Z` a `8 u/s`, `beacon` em `(0,2,-12)`, 60 passos fixos de `1/60 s` → `frameIndex = 60`, `simulationStep = 60`, `ship` em `(0,2,-8)`). Inclui marcadores assimétricos coloridos (torre vermelha, bloco verde, esfera/coluna azul, pilar magenta, barra branca e asas vermelha/verde na nave), vistas `gameplay` e `lateral`, e uma mutação inequívoca entre capturas para detectar leitura atrasada ou imagem reutilizada.

Configuração determinística aplicada durante a captura: `RenderScale = 1.0`, `TemporalAntiAliasingEnabled = false`, `AutoExposure = Disabled`, `DynamicRenderScale = default`, `AsyncPipelineCompilationEnabled = false`, `MotionBlurSeconds = 0`, `WindStrength = 0`, `cloudCoverage = 0`, `bloomIntensity = 0`, `ambientOcclusionStrength = 0`, `VSyncEnabled = false`.

## Integração pendente com partes 02, 03 e 05

- Esta entrega compila e executa de forma totalmente independente com dados locais para `beacon-flight` / `approach`.
- Quando 02 (controle de tempo/checkpoints), 03 (snapshots JSON) e 05 (regras espaciais) forem integrados, o orquestrador poderá correlacionar os relatórios pelos identificadores `scenario`, `checkpoint`, `frameIndex`, `simulationStep` e `presentedFrameIndex` sem depender apenas do número do frame.
