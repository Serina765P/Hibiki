# The receiver is not minified in the current release configuration, but these rules keep the
# protocol model intact if shrinking is enabled later.
-keepattributes *Annotation*, InnerClasses, EnclosingMethod

-keep class com.lanspeaker.receiver.protocol.** { *; }
-keep class com.lanspeaker.receiver.audio.JitterBuffer { *; }

# Android entry points referenced from the manifest.
-keep class com.lanspeaker.receiver.ui.MainActivity { *; }
-keep class com.lanspeaker.receiver.service.ReceiverService { *; }
