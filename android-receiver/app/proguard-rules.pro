# The receiver is not minified in the current release configuration, but these rules keep the
# protocol model intact if shrinking is enabled later.
-keepattributes *Annotation*, InnerClasses, EnclosingMethod

-keep class io.github.serina765p.hibiki.protocol.** { *; }
-keep class io.github.serina765p.hibiki.audio.JitterBuffer { *; }

# Android entry points referenced from the manifest.
-keep class io.github.serina765p.hibiki.ui.MainActivity { *; }
-keep class io.github.serina765p.hibiki.service.ReceiverService { *; }
