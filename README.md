# Monitor de red

Aplicación para Windows que vigila tu conexión a internet sin parar, registra las caídas y la latencia alta, e indica si el fallo parece del proveedor o de tu red local.

- Panel con disponibilidad, gráfica de latencia e incidentes, hasta 90 días.
- Avisos de Windows cuando empieza y termina un problema.
- Detección de fallos de DNS: hay conexión, pero las páginas no abren.
- Reporte mensual que compara la disponibilidad medida con la prometida en el contrato.
- Ruta hasta internet guardada en cada incidente, y notas con el ticket y la respuesta del proveedor.
- Informe para imprimir o guardar en PDF, y exportación a Excel.
- Diagnóstico de la conexión, test de velocidad y ping en vivo.

## Cómo usarlo

Necesitas Windows 10 u 11 de 64 bits. No hay que instalar nada más.

1. Pulsa **Code** y luego **Download ZIP**, y descomprime la carpeta.
2. Haz doble clic en `compilar.bat`. Crea `DiagnosticoRed.exe` con el compilador que ya incluye Windows.
3. Abre `DiagnosticoRed.exe`. Aparece un icono junto al reloj y el panel se abre en `http://localhost:7321`.

Para dejarlo vigilando, haz clic derecho en el icono y marca **Iniciar con Windows**. Si cierras el navegador, la vigilancia sigue; para detenerla, elige **Salir y dejar de vigilar**.

## Configuración

En `config.json` puedes cambiar los destinos que se comprueban, cada cuántos segundos y a partir de qué latencia avisar. Reinicia la aplicación para aplicar los cambios.

## Privacidad

El panel solo se abre desde el propio equipo, y las mediciones se guardan en la carpeta `datos`, sin enviarse a ningún sitio. La aplicación sí se conecta a internet para medir: hace ping y otras comprobaciones contra servidores públicos y, si lanzas el test de velocidad, usa los servidores indicados en `config.json`.

## Ten en cuenta

- La causa de cada corte es una deducción, no una prueba definitiva.
- Los cortes de menos de unos 5 segundos pueden no registrarse.
- El test de velocidad gasta muchos datos y frena la conexión mientras dura.

Más detalles en [LEEME.md](LEEME.md).

## Licencia

[MIT](LICENSE): puedes usarlo, modificarlo y compartirlo, conservando el aviso de autoría. Se ofrece sin garantía.
