import { provideHttpClient } from '@angular/common/http';
import { bootstrapApplication } from '@angular/platform-browser';
import { CatalogComponent } from './catalog/catalog.component';

bootstrapApplication(CatalogComponent, { providers: [provideHttpClient()] })
  .catch((error: unknown) => console.error(error));
