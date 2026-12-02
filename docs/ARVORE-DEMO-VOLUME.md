# PhoneBox — Árvore de demonstração: volume e mute

Mapa dos caminhos de configuração conferido no código do PhoneBox **0.9.30** (agente em `http://127.0.0.1:8765`).
Legenda: ✅ funciona · ⚠️ limitado · ❌ não existe nativamente.

## Árvore geral

```text
PhoneBox 0.9.30
│
├── 🌐 Configurações do agente (http://127.0.0.1:8765)
│   ├── Páginas ────────────────┬── Widget "Volume" ✅ (slider, −, +, silenciar)
│   │                           ├── Widget "Shortcut grid" ✅ (grade de atalhos)
│   │                           ├── Widget "Big button" ✅ (um atalho grande)
│   │                           └── Widget "Keyboard shortcuts" ✅ (botões do Control Deck)
│   │
│   ├── Atalhos ────────────────┬── "Pressionar teclas" ✅ → volumeup / volumedown / mute
│   │                           └── Atalho pronto "mute" ✅ (builtin:mute)
│   │
│   ├── Geral → Control Deck ───┬── Vínculo de controle ✅ → tipo "keys" → destino volumeup/...
│   │                           └── ID do controle ✅ → colar no widget "Keyboard shortcuts"
│   │
│   └── Geral → Exibição ───────┴── "Teclas de volume mudam de página" ⚠️
│                                   └─ desligar → teclas voltam ao volume do TELEFONE, não do PC
│
├── 📱 Celular (Android)
│   ├── Página de demonstração ✅
│   │   ├── Volume (slider + − + + + 🔇)
│   │   ├── Big button → atalho "mute"
│   │   └── Shortcut grid → volumeup / volumedown
│   └── Teclas físicas de volume ⚠️
│       ├── VOL+ → página anterior
│       └── VOL− → próxima página
│
└── 💻 PC (Windows)
    ├── Recebe teclas sintéticas do telefone ✅ (SendInput)
    └── Hotkey global configurável no PhoneBox ❌ (use AutoHotkey por fora, se precisar)
```

## 1) Widget visual de volume ✅ — o caminho mais direto

```text
Configurações → Páginas → escolher/criar página → adicionar widget
└── Categoria "Computer" → "Volume" (🔊, 2×3)
    ├── Arrastar o slider → define o nível 0–100 (debounce de 80 ms)
    ├── Botão "−" → Step(−5)
    ├── Botão "+" → Step(+5)
    └── Botão "Silenciar" → ToggleMute()
```

- Catálogo: `agent/PhoneBox.Agent/widgets.json:28` (`type: "volume"`).
- Renderização e botões: `android/app/src/main/assets/www/widgets/pc.js:1795-1838`.
- Endpoint do agente: `Program.cs:1136-1148` (`op=mute`, `op=up`, `op=down`, `level=<n>`).
- Qualquer `level > 0` remove o mute (`AudioControl.cs:25-26`).
- Não precisa criar atalho, binding nem ID: o widget já chama o agente direto.

## 2) Teclas físicas de volume do celular ⚠️ — não controlam o PC

```text
Configurações → Geral → Exibição
└── [x] Teclas de volume mudam de página        (padrão: ligado)
    ├── Ligado  → VOL+ = página anterior, VOL− = próxima página
    └── Desligado → o Android volta a usar as teclas no volume do próprio telefone
```

- Config: `display.volumeKeys` (`config.default.json:56`, `settings.html:799`).
- Handler: `MainActivity.kt:633-644` — só converte `KEYCODE_VOLUME_UP/DOWN` em `prev`/`next`.
- **Não existe** handler que envie a tecla física do telefone ao agente para mudar o volume do PC.
- Se o objetivo é controlar o **som do PC**, use o item 1 ou o 3; deixar as teclas físicas trocando de página é o comportamento normal.

## 3) Botões de atalho / Control Deck ✅ — quando você quer teclas nomeadas

### 3A) Atalhos (`cfg.shortcuts`) — recomendado para mute/up/down

```text
Configurações → Atalhos → Nova tecla / Novo atalho
├── Rótulo: "Aumentar volume"
├── "O que ele faz" → "Pressionar teclas"
├── "Teclas": volumeup          (ou volumedown / mute; aceita volup, voldown)
├── Salvar → copiar o Id do atalho
└── Repetir para os outros dois
    └── Já existe um atalho pronto "mute" (builtin:mute, id "mute")

Configurações → Páginas → adicionar widget
├── "Shortcut grid" → opção "ids" → colar os Ids (vários)
└── "Big button" → opção "id" → colar um Id
```

- Campos: `settings.html:3270`, `3355-3357`, `3371`.
- Envio: `Shortcuts.cs:228-230` → `KeySender.SendKeys()`.
- Tabela de teclas: `KeySender.cs:104` — `mute` = `0xAD`, `volumeup` = `0xAF`, `volumedown` = `0xAE`.
- No Windows o atalho "mute" embutido usa `VK_VOLUME_MUTE` (`Shortcuts.cs:292-294`); no macOS/Linux usa `ToggleMute()`.
- Clique no widget: `main.js:795-805` → `POST /api/run/{id}`.

### 3B) Control Deck (`cfg.controls.actions`) — quando você quer um "controle" separado

```text
Configurações → Geral → Control Deck → Vínculos de controle → Adicionar controle
├── Ativado: sim
├── Tipo de controle: keys
├── Rótulo: "Volume +"
├── Destino: volumeup        (ou Ctrl+Shift+M, mute, volumedown…)
├── ID do controle: control-xxxxxxxx  → copiar
└── Salvar

Configurações → Páginas → widget "Keyboard shortcuts" (hotkeys)
└── opção "ids" → colar o ID do controle
```

- Campos: `settings.html:3637`, `3645`, `3516`.
- Despacho: `ControlDeck.cs:438-453` → `KeySender.SendKeys(action.Target)`.
- Filtro e clique do widget: `controls.js:237-258` → `POST /api/controls/command/action?id=…`.
- Diferença prática: os atalhos de 3A aparecem no Control Deck com ID `shortcut:<id>` (`ControlDeck.cs:516-517`). Use **um dos dois sistemas**, não os dois para a mesma coisa.

## 4) Atalhos de teclado no PC ❌ — não existe no PhoneBox

```text
PC
├── ❌ nenhum RegisterHotKey / hook de teclado global no agente
├── ❌ nenhuma opção "hotkey" na interface
└── ⚙️ workaround externo (fora do repo):
    └── AutoHotkey / utilitário semelhante → POST http://127.0.0.1:8765/api/run/<id-do-atalho>
                                          ou POST http://127.0.0.1:8765/api/controls/command/action?id=<id>
```

- Sentido existente é o contrário: telefone → PC (`KeySender.cs:154-161`).
- Menu do tray só tem versão/status, Settings, Open panel, Edit config, Open log, Autostart e Quit (`Tray.cs:67-111`).

## Receita recomendada para a demonstração

```text
1. Configurações → Páginas → nova página "Som"
2. Adicionar: Computer → Volume            (slider + − + + + Silenciar)
3. Configurações → Atalhos:
   ├─ "volumeup"   → id copiado
   ├─ "volumedown" → id copiado
   └─ usar o atalho pronto "mute"
4. Voltar em Páginas → adicionar Shortcut grid com os 3 ids
5. Salvar e abrir no telefone
6. Teste: tocar +, −, Silenciar e os 3 botões da grade
7. Deixar "Teclas de volume mudam de página" como está (é o comportamento padrão)
```

### Checklist de verificação

- [ ] O slider move e o volume do Windows acompanha.
- [ ] `+` sobe 5, `−` desce 5.
- [ ] "Silenciar" alterna o mute; mover o slider acima de 0 retira o mute.
- [ ] Os três botões da grade disparam `volumeup`, `volumedown` e `mute`.
- [ ] VOL+/VOL− físicos continuam trocando de página (esperado).

---
Arquivo gerado para demonstração; nenhuma configuração existente foi alterada.
