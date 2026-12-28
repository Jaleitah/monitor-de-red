# Monitor de red

Vigila la conexión de una sede: registra caídas del proveedor, latencia alta y pérdida de datos.

Abre `DiagnosticoRed.exe`. Aparece un icono junto al reloj y el panel se abre en `http://localhost:7321`.
Puedes cerrar el navegador: la vigilancia sigue mientras esté el icono. Para detenerla, clic derecho en el icono y **Salir**.

No necesita instalación ni permisos de administrador. `config.json` y la carpeta `web` deben estar junto al `.exe`.

## Para dejarlo en la sede

1. Copia la carpeta a un equipo que esté siempre encendido, mejor por cable.
2. Clic derecho en el icono y marca **Iniciar con Windows**.
3. Desactiva la suspensión en Windows, o pon `"evitarSuspension": true` en `config.json`.
4. En el panel, usa **Cambiar nombre** para poner el nombre de la sede.

Cada red se guarda por separado, según el router. Si llevas el portátil a casa, sus datos no se mezclan.

## Reporte mensual para el proveedor

1. En **Datos del contrato**, escribe el proveedor y la disponibilidad que promete, por ejemplo 99,5 %.
2. En **Periodo**, elige el mes. El panel dice si se cumplió y cuánto tiempo sin servicio se permitía.
3. En cada incidente, **Detalle** muestra hasta dónde llegaba la conexión y permite anotar el ticket, el contacto y la respuesta.
4. Pulsa **Imprimir informe** para guardarlo en PDF, o **Exportar a Excel**.

El límite se calcula sobre el mes completo y solo cuenta las caídas atribuidas al proveedor.

## Ajustes de vigilancia (`config.json`)

- `destinos`: direcciones IP que se comprueban.
- `cadaSegundos`: tiempo entre comprobaciones.
- `latenciaAltaMs` y `perdidaAltaPorcentaje`: límites para registrar un incidente.
- `avisos`: notificaciones de Windows.

Los cambios se aplican al volver a abrir la aplicación.

## Archivos

- `datos/`: lo registrado. Haz copia de esta carpeta para conservarlo. Incluye tus notas (`notas.json`) y los datos del contrato (`contratos.json`).
- `agente/`: programa en C#. Tras cambiarlo, ejecuta `compilar.bat`.
- `pruebas/probar.bat`: comprueba el detector con cortes simulados.
- `web/`: la interfaz.
- `historial.jsonl`: los tests de velocidad guardados.
- `errores.log`: solo aparece si algo falla.

## Servidores de velocidad

La app usa el primero de `config.json`. Si limita las pruebas o no responde, repite el test con el siguiente.
Para usar el tuyo, instala LibreSpeed en un VPS y ponlo el primero de la lista:

```json
{
  "nombre": "Mi servidor",
  "urlDescarga": "https://tu-servidor/backend/garbage.php?ckSize=100",
  "urlSubida": "https://tu-servidor/backend/empty.php"
}
```

## Precisión

- Los cortes de menos de unos 5 segundos pueden no registrarse.
- Si el router tiene el ping bloqueado, la aplicación comprueba que sigue encendido por ARP. Así distingue también en esas redes una caída del proveedor de un corte local; la pérdida de datos sí queda «Sin determinar».
- Un fallo de DNS se registra cuando hay conexión pero ningún servidor DNS del equipo resuelve nombres. No resta disponibilidad. Solo se detecta si el DNS ya había funcionado desde que se abrió la aplicación en esa red.
- La ruta se mide al detectar una caída, latencia alta o pérdida, y se compara con la de un momento sin problemas. Muchos equipos no contestan a esa prueba aunque funcionen.
- La causa es una deducción: si el router responde y ningún destino lo hace, apunta al proveedor. Un fallo del propio router o de su módem puede confundirse.
- Mientras se hace un test de velocidad, la vigilancia se detiene.
- La subida se contrasta con lo que envía de verdad el adaptador, porque Windows acepta datos que aún no han salido.
- El servidor de reserva está más lejos que el principal: sus resultados pueden salir más bajos.
- Un destino que no responde al ping no siempre está caído: algunos lo bloquean a propósito.
