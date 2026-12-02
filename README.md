
# Grayjay Desktop
Grayjay is a multi-platform media application that allows you to watch content from multiple platforms in a single application. Using an extendable plugin system developers can make new integrations with additional platforms. Plugins are cross-compatible between Android and Desktop.

FUTO is an organization dedicated to developing, both through in-house engineering and investment, technologies that frustrate centralization and industry consolidation.

For more elaborate showcase of features and downloads, check out the website.
Website: https://grayjay.app/desktop/

**NOTE for MacOS Users:** Our Apple signing/notarization is not entirely done yet, thus you have to run the following command once to run the application.
```
xattr -c ./Grayjay_osx-arm64.app

```
or
```
xattr -c ./Grayjay_osx-x64.app
```


### Home
Here you find the recommendations found on respective applications.

![Home](https://gitlab.futo.org/videostreaming/Grayjay.Desktop/-/raw/master/imgs/home.PNG)


### Sources
Here you install new source plugins, change which sources are used, or configure your source behavior.

![Sources](https://gitlab.futo.org/videostreaming/Grayjay.Desktop/-/raw/master/imgs/sources.PNG)

### Details
Here is an example of what the video player looks like, we support various views so that you can view the video how you like. By default we show a theater view that becomes smaller when reading comments, while not entirely hiding it.

|  |  |
|--|--|
| ![Details 1](https://gitlab.futo.org/videostreaming/Grayjay.Desktop/-/raw/master/imgs/detail1.PNG) | ![Details 2](https://gitlab.futo.org/videostreaming/Grayjay.Desktop/-/raw/master/imgs/detail2.PNG) |

### Downloads
Grayjay also supports downloads, allowing offline viewing of videos, as well as exporting them to files usable outside of Grayjay.

![Downloads](https://gitlab.futo.org/videostreaming/Grayjay.Desktop/-/raw/master/imgs/download.PNG)

### Channel
![Channels](https://gitlab.futo.org/videostreaming/Grayjay.Desktop/-/raw/master/imgs/channel.PNG)


### More..
Grayjay Desktop has way more features than this, but for that, check out the website or download it yourself!



## NixOS config

Below a NixOS configuration in case you like to use Grayjay on NixOS.
```
(pkgs.buildFHSEnv {
  name = "fhs";
  targetPkgs = _: with pkgs; [
    libz
    icu
    libgbm
    openssl # For updater

    xorg.libX11
    xorg.libXcomposite
    xorg.libXdamage
    xorg.libXext
    xorg.libXfixes
    xorg.libXrandr
    xorg.libxcb

    gtk3
    glib
    nss
    nspr
    dbus
    atk
    cups
    libdrm
    expat
    libxkbcommon
    pango
    cairo
    udev
    alsa-lib
    mesa
    libGL
    libsecret
  ];
}).env
```


## Plugin development: async HTTP

The `AsyncHttp` bridge feature provides Promise-returning `requestAsync`,
`requestWithBodyAsync`, `GETAsync`, `POSTAsync`, and `batch().executeAsync()` on
`http`. The `AsyncHttpImp` feature provides the same methods on `httpimp`,
including its existing trailing request options for impersonation and timeouts.
The default clients from `getDefaultClient(useAuth)` also expose these methods;
client methods take a byte-response flag after headers and have no auth argument.

```js
source.enable = async function () {
    const response = await http.GETAsync("https://example.com/config", {}, false);
    // Initialization finishes before the host calls other source methods.
};
```

Requests run on workers. Inputs are copied before dispatch; byte responses are
converted to ArrayBuffers in V8. Disabling a plugin cancels host waits and prevents
late callbacks; a transfer already running on a worker finishes or times out.

The local-server tests exercise both transports without contacting a media service:

```sh
# Linux: materialize the curl libraries in deps first, or point LD_LIBRARY_PATH at an installed copy.
LD_LIBRARY_PATH="$PWD/Grayjay.ClientServer/deps/linux-x64${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}" \
  dotnet test Grayjay.Engine/Grayjay.Engine.Tests/Grayjay.Engine.Tests.csproj --filter 'FullyQualifiedName!~YoutubeTest'
dotnet test Grayjay.Desktop.Tests/Grayjay.Desktop.Tests.csproj --filter 'FullyQualifiedName~PlatformClientPoolTests'
```
