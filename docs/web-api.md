# CRUN Web API v2

Carga `/cdn/js/crun.js?v=2.0.0` en una página HTTPS. La librería expone
`window.Crun`. El navegador debe permitir las conexiones locales a CRUN.

```js
document.querySelector("#connect").addEventListener("click", async () => {
  const crun = await Crun.connect({ access: "write" });
  const { entries } = await crun.files.list();
  const job = await crun.jobs.copy("original.txt", "copia.txt");
  const result = await crun.jobs.wait(job.id, {
    onProgress: ({ bytesCopied }) => updateProgress(bytesCopied),
  });
  showResult(entries, result);
});
```

`Crun.connect()` lanza la solicitud desde el clic y espera a que Windows confirme
el permiso y la carpeta. El permiso predeterminado es `read`. El origen
completo se muestra antes de abrir el selector de carpetas. Una autorización
dura hasta dos horas. `Crun.resume()` recupera la sesión de esa pestaña y
devuelve `null` si no puede usarla. `Crun.probe()` comprueba el estado sin
abrir el programa. `crun.revoke()` revoca esa sesión y cancela sus trabajos.
El icono **CRUN Web** permite revocar todas las sesiones o cerrar el agente.

Las rutas son relativas a `http://127.0.0.1:51214/api/v2/`. El transporte
usa HTTP local. Cada solicitud lleva el `Origin` de la web. Las operaciones
autorizadas requieren además el token de sesión mediante
`Authorization: Bearer …`. Un `401` requiere volver a autorizar. El SDK
devuelve un `CrunError` con `code` y `status`.

| Método y ruta | SDK | Parámetros |
| --- | --- | --- |
| `GET status` | `Crun.probe` | Versión de API, versión del binario y funciones disponibles |
| `POST session` | `Crun.connect` | JSON con `nonce` de la apertura aprobada y `access` (`read` o `write`) |
| `GET session` | `Crun.resume` | Nombre de la carpeta, origen, capacidades y caducidad |
| `POST session/revoke` | `crun.revoke` | JSON vacío |
| `GET files/list` | `files.list` | `path`, `offset`. Devuelve hasta 200 entradas y `nextOffset` |
| `GET files/stat` | `files.stat` | `path`. Devuelve nombre, tipo, tamaño y fecha UTC |
| `GET files/read` | `files.readText`, `files.readBytes` | `path`. El SDK entrega texto UTF-8 o un `Uint8Array` |
| `POST files/write` | `files.write` | `path` y cuerpo de hasta 8 MiB. Sustituye el archivo al terminar la escritura |
| `POST files/mkdir` | `files.mkdir` | JSON con `path` |
| `POST files/move` | `files.move` | JSON con `source` y `destination`. El destino debe estar libre |
| `POST jobs/copy` | `jobs.copy` | JSON con `source` y `destination`. Copia un archivo a un destino libre |
| `GET jobs/status` | `jobs.status`, `jobs.wait` | `id`. Devuelve estado y bytes copiados |
| `POST jobs/cancel` | `jobs.cancel` | JSON con `id` |

Las rutas de archivo son relativas a la carpeta aprobada. La lista y los
metadatos aceptan una ruta vacía para la raíz. Las operaciones rechazan rutas
absolutas, nombres reservados y puntos de reanálisis de Windows. Los trabajos
pertenecen a la sesión que los creó. Una copia cancelada elimina su archivo
temporal. El agente se ejecuta con permisos de usuario estándar.

La API v2 es para operaciones de carpeta y trabajos aprobados. La CLI, la
versión de ensamblado que usa el protocolo anterior y los métodos web de
compatibilidad se mantienen. Para programas nuevos usa `Crun`.

## Desarrollo

- Fuente del SDK: `CRUNInstaller/WebScript.js`.
- Compila Debug y ejecuta `node --test tests/web-api.test.cjs` en Windows.
  La prueba usa HTTP local real y simula la interacción de aprobación.
- Para probar Windows y el navegador juntos instala el binario actualizado
  y abre una página en el origen web real.
