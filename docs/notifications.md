# Notificaciones

La campana del encabezado cuenta los avisos sin leer de la cuenta activa. Al abrir un aviso se registra la lectura en esa cuenta. «Marcar todas como leídas» registra las lecturas de su bandeja. Las decisiones sobre ausencias y devoluciones se guardan desde sus acciones de aprobación o rechazo. El estado de lectura es independiente del estado de la solicitud.

Los administradores con acceso a la semana del solicitante reciben los avisos de una solicitud de ausencia, una solicitud de devolución o una actividad personal nueva. Cada solicitud agrupada genera un aviso por destinatario. El solicitante recibe un aviso cuando se aprueba o rechaza la solicitud. El detalle de una actividad personal ajena muestra el intervalo ocupado y conserva privados su título personalizado y su descripción.

Una asignación efectiva avisa al nuevo responsable. Editar una actividad conservando su responsable o mover su planificación semanal conserva la bandeja del responsable. Los comentarios de Radar y de actividades usan `@` y selección de una persona con acceso al hilo. Responder a un comentario avisa al autor si había mencionado a quien responde. Una respuesta que también menciona al autor genera un solo aviso para él. Quien realiza la acción queda excluido.

La aplicación consulta en el servidor la identidad, el destinatario y el permiso vigente para el elemento. Si un destino se elimina, se archiva o su acceso cambia, el aviso muestra «Ya no disponible». Los enlaces a una actividad o a Radar abren el detalle o hilo y señalan el comentario exacto.

Una solicitud abre `/mi-semana?aviso=<id>` en la semana de la persona que la solicitó, con el modal de la fecha correspondiente. La consulta conserva la preferencia de semana predeterminada y abre el grupo completo o la devolución exacta aunque su estado resuelto la haya quitado de la franja semanal. El modal muestra el solicitante, las fechas, las horas originales y el estado. Al abrir una devolución resuelta, sus acciones quedan cerradas aunque el mismo bloque tenga otra devolución pendiente. Entrar directamente por la URL consulta el detalle sin marcar el aviso como leído. Al cerrar el modal se actualiza la semana seleccionada.

La migración `InAppNotifications` agrega la tabla de avisos y los campos opcionales de mención y respuesta en los comentarios. Los comandos guardan el aviso en la misma transacción que el cambio que lo genera. Los registros existentes se conservan. La reversión se detiene si hay avisos o metadatos de menciones y respuestas guardados.
