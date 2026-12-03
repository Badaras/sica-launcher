# SICA Launcher

Aplicativo desktop Windows (**C# / WPF / .NET 8**) empacotado em **um único executável portátil (`SicaLauncher.exe`)** para detectar, configurar e operar o ambiente de desenvolvimento do **SICA** no **VS Code + WildFly 18 + Java 8**.

## O que ele faz

- **Detecção automática em `C:\` e `D:\`:**
  - Projeto SICA (funciona tanto direto no repositório Git quanto em uma pasta pai contendo `sica-web\`)
  - JDK 8 (prioriza 64-bit e a atualização mais recente)
  - Apache Maven
  - WildFly 18 (lê automaticamente a porta HTTP real do `standalone.xml`, verifica `SicaDS`, `AMBIENTE=DESE` e `IGNORAR_TAREFAS_PERIODICAS`)
  - VS Code e extensões (`vscjava.vscode-java-pack`, `redhat.vscode-xml` e alerta/remoção de conflito com `oracle.oracle-java`)
- **Suporte a pastas/discos separados:** o projeto e o `.exe` podem ficar em `D:\...` enquanto WildFly, JDK 8 e Maven ficam em `C:\...` (ou vice-versa).
- **Sem sujar o Git:** quando usado dentro de um repositório Git, adiciona `.vscode/` e `SicaLauncher.exe` em `.git/info/exclude` (exclusão local, sem alterar `.gitignore`).
- **Download automático dos sites oficiais (quando faltar alguma ferramenta):**
  - Ao abrir, se faltar **JDK 8**, **Maven**, **WildFly 18** ou **VS Code**, o launcher pergunta se você quer baixar e instalar automaticamente direto das fontes oficiais (Eclipse Adoptium, Apache Archive, JBoss e Microsoft) em `C:\sica-tools\` (sem exigir permissão de administrador) ou abrir as páginas oficiais no navegador.
  - Se baixar o **WildFly 18** oficial zerado, ele já instala o driver oficial `mssql-jdbc-13.2.1.jre8.jar`, configura `AMBIENTE=DESE` + `IGNORAR_TAREFAS_PERIODICAS=true` e abre uma janela local para configurar o datasource `java:/SicaDS` no `standalone.xml` (sem salvar senhas no Git).
- **Gerenciador de Banco de Dados (`java:/SicaDS`) com Perfis Locais:**
  - Lê automaticamente o `SicaDS` atual do `standalone.xml`, exibe o banco ativo no topo da janela e permite editar **Host, Porta, DatabaseName**, **String JDBC**, **Usuário, Senha** e **Pool** (`min-pool-size`, `max-pool-size`, `prefill`) com preview do XML ao vivo e teste de porta TCP.
  - Permite salvar múltiplos perfis localmente em `%APPDATA%\SicaLauncher\db-profiles.json` (ex.: homologação, cópia de produção, dev local) para alternar de banco com 1 clique — se o WildFly estiver rodando, aplica via CLI + `:reload` automaticamente.
- **Configuração 1-clique:** cria `C:\DESE\apk` e `C:\DESE\log\siscomex`, gera `.vscode/` (`settings.json`, `tasks.json`, `launch.json`, `extensions.json` e `scripts/`), ativa `IGNORAR_TAREFAS_PERIODICAS=true` (com backup do `standalone.xml`) e ajusta as extensões do VS Code.
- **Operação 1-clique no dia a dia:** Iniciar SICA completo, Iniciar/Parar WildFly (debug `8787`), Build Maven, Deploy Exploded, Redeploy Rápido, Auto-Sync (`.xhtml`/`.js`/`.css` + `.class`), Testar `SicaDS`, Limpar Servidor, Metamodelo JPA, Abrir VS Code, Abrir Navegador e acompanhar `server.log` ao vivo.

---

## Estrutura do código

```text
sica-launcher/
├── SicaLauncher.csproj              # Projeto WPF .NET 8 + configurações de publish single-file
├── GlobalUsings.cs                  # Usings globais
├── App.xaml / App.xaml.cs           # Tema escuro e estilos de botões/inputs
├── MainWindow.xaml / .xaml.cs       # Interface do launcher, eventos e tail de server.log
├── Dialogs/
│   ├── MissingToolsDialog.xaml/.cs  # Prompt automático para baixar ferramentas dos sites oficiais
│   └── SicaDsDialog.xaml/.cs        # Formulário local para configurar datasource java:/SicaDS
├── Models/
│   └── LauncherConfig.cs            # Persistência (%APPDATA%\SicaLauncher\config.json) e modelo de diagnóstico
├── Services/
│   ├── EnvironmentDetector.cs       # Scanner automático (SICA, JDK 8, Maven, WildFly, VS Code, portas)
│   ├── OfficialDownloader.cs        # Download com progresso dos sites oficiais (Adoptium, Apache, JBoss, VS Code)
│   ├── VsCodeConfigGenerator.cs     # Gerador de .vscode/*, scripts .ps1, .git/info/exclude e standalone.xml
│   └── ProcessRunner.cs             # Execução de Maven, WildFly, Deploy, Auto-Sync, CLI (SicaDS/shutdown)
├── build.ps1                        # Script rápido para gerar publish\SicaLauncher.exe
└── .github/workflows/release.yml    # Build automático do .exe no GitHub Actions (tags v*)
```

---

## Pré-requisitos para desenvolver

- Windows 10/11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (ou superior)
- VS Code (com C# Dev Kit) ou Visual Studio 2022

## Como rodar e compilar

### Executar em modo desenvolvimento
```powershell
dotnet run
```

### Gerar o `SicaLauncher.exe` portátil (arquivo único para compartilhar)
```powershell
.\build.ps1
```
O executável será gerado em `publish\SicaLauncher.exe` (não exige .NET instalado na máquina destino).

Para gerar uma versão bem menor (~300 KB, para máquinas que já tenham .NET 8 Desktop Runtime):
```powershell
.\build.ps1 -Leve
```

---

## Como usar o `SicaLauncher.exe`

1. Coloque o `SicaLauncher.exe` dentro da pasta raiz do projeto SICA (ex.: `D:\git\sica\` ou `D:\fabrica\projetos\sica\`) — ou em qualquer pasta, como a Área de Trabalho.
2. Execute o `SicaLauncher.exe`.
3. Confira os caminhos detectados (use **Procurar...** se algum item estiver em local personalizado).
4. Clique em **Configurar Tudo Automaticamente (1-Clique)**.
5. Clique em **INICIAR SICA COMPLETO** (ou use os botões individuais do painel de controle).
6. No VS Code, use `F5` com **`WildFly: anexar debug + auto-sync`** para conectar breakpoints e hot code replace na porta `8787`.

> **Observação:** nenhum usuário, senha, IP ou string de conexão é armazenado neste repositório. Os dados de banco ficam apenas no `standalone.xml` local de cada máquina.
